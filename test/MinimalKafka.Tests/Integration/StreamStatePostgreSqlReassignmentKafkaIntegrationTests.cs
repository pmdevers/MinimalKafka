using System.Collections.Concurrent;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Stream;
using Npgsql;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamStatePostgreSqlReassignmentKafkaIntegrationTests : IAsyncLifetime
{
    private const string Topology = "postgresql-state-reassignment";
    private const string Store = "state";
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-postgresql-recovery-kafka-{Guid.NewGuid():N}")
        .Build();
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16")
        .WithName($"minimalkafka-postgresql-recovery-db-{Guid.NewGuid():N}")
        .Build();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await _kafka.StartAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _kafka.DisposeAsync();
        }
        finally
        {
            await _postgres.DisposeAsync();
        }
    }

    [KafkaIntegrationFact]
    public async Task FreshOwner_RestoresBeforeFirstHandler_AndPersistsInSeparatePostgreSqlNamespace()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var input = new TopicPartition($"postgresql-recovery-input-{suffix}", 0);
        var group = $"postgresql-recovery-group-{suffix}";
        var firstNamespace = $"first-{suffix}";
        var secondNamespace = $"second-{suffix}";
        var recovery = new StreamStateRecoveryOptions
        {
            Enabled = true,
            ApplicationId = group,
            StoreNames = [input.Topic, Store],
            RestoreTimeout = TimeSpan.FromSeconds(20)
        };
        var events = new ConcurrentQueue<Observation>();
        var firstAssigned = NewSignal();
        var firstRevoked = NewSignal();
        var secondAssigned = NewSignal();

        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress()
        }).Build();
        await admin.CreateTopicsAsync(new[] { Topic(input.Topic) }.Concat(
            recovery.StoreNames.Select(name => Topic(
                recovery.GetChangelogTopicForNamedTopology(Topology, name), compact: true))));
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            Acks = Acks.All
        }).Build();

        await using var first = new RunningHost(CreateHost("a-first", firstNamespace, firstAssigned, firstRevoked));
        await first.StartAsync();
        await firstAssigned.Task.WaitAsync(TimeSpan.FromSeconds(45));
        await SendAsync("seed");
        await WaitForOffsetAsync(1);
        await SendAsync("update");
        await WaitForOffsetAsync(2);
        await SendAsync("delete");
        await WaitForOffsetAsync(3);
        var initial = events.ToArray();
        Assert.Equal(["seed", "update", "delete"], initial.Select(item => item.Command));
        Assert.All(initial, item => Assert.Equal("a-first", item.Owner));
        Assert.NotNull(initial[0].TaskId);
        Assert.Equal("one"u8.ToArray(), initial[1].Live);
        Assert.Equal("old"u8.ToArray(), initial[2].Deleted);

        // The second owner shares the database, but has no local state in its own namespace.
        Assert.Empty(await ReadNamespaceAsync(secondNamespace));
        await using var second = new RunningHost(CreateHost("z-second", secondNamespace, secondAssigned, NewSignal()));
        await second.StartAsync();
        await WaitUntilAsync(async () =>
        {
            var groups = await admin.DescribeConsumerGroupsAsync([group]);
            return groups.ConsumerGroupDescriptions.Single().Members.Count == 2;
        }, "both hosts joining the consumer group");
        Assert.False(secondAssigned.Task.IsCompleted);
        await first.StopAsync();
        await firstRevoked.Task.WaitAsync(TimeSpan.FromSeconds(45));
        await secondAssigned.Task.WaitAsync(TimeSpan.FromSeconds(45));

        await SendAsync("inspect-and-change");
        await WaitForOffsetAsync(4);
        var restored = Assert.Single(events, item => item.Owner == "z-second");
        Assert.Equal("inspect-and-change", restored.Command);
        Assert.Equal(initial[0].TaskId, restored.TaskId);
        Assert.Equal(0, restored.Partition);
        Assert.Equal("two"u8.ToArray(), restored.Live);
        Assert.Null(restored.Deleted);
        Assert.Equal("stable"u8.ToArray(), restored.Untouched);
        Assert.Equal(2, restored.Items.Count);
        Assert.Contains(restored.Items, item => item.SequenceEqual("two"u8.ToArray()));
        Assert.Contains(restored.Items, item => item.SequenceEqual("stable"u8.ToArray()));

        await SendAsync("verify");
        await WaitForOffsetAsync(5);
        var after = Assert.Single(events, item => item.Command == "verify");
        Assert.Equal("z-second", after.Owner);
        Assert.Equal(restored.TaskId, after.TaskId);
        Assert.Equal("three"u8.ToArray(), after.Live);
        Assert.Null(after.Deleted);
        Assert.Null(after.Untouched);
        Assert.Equal("three"u8.ToArray(), Assert.Single(after.Items));
        Assert.Equal(5, events.Count);
        await second.StopAsync();

        var originalState = await ReadNamespaceAsync(firstNamespace);
        Assert.Equal(2, originalState.Count);
        Assert.Equal("two"u8.ToArray(), originalState["live"]);
        Assert.Equal("stable"u8.ToArray(), originalState["untouched"]);
        Assert.False(originalState.ContainsKey("deleted"));
        var secondState = await ReadNamespaceAsync(secondNamespace);
        Assert.Single(secondState);
        Assert.Equal("three"u8.ToArray(), secondState["live"]);

        IHost CreateHost(string owner, string storeNamespace, TaskCompletionSource assigned, TaskCompletionSource revoked)
        {
            var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddMinimalKafka(builder => builder
                    .WithGroupId(group)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithPartitionsAssignedHandler((_, partitions) =>
                    {
                        if (partitions.Contains(input))
                        {
                            assigned.TrySetResult();
                        }
                    })
                    .WithPartitionsRevokedHandler((_, partitions) =>
                    {
                        if (partitions.Any(partition => partition.TopicPartition == input))
                        {
                            revoked.TrySetResult();
                        }
                    })
                    .WithConfiguration(options =>
                    {
                        options.Common["bootstrap.servers"] = _kafka.GetBootstrapAddress();
                        options.Consumer["group.instance.id"] = owner;
                        options.Consumer["partition.assignment.strategy"] = "range";
                        options.Consumer["allow.auto.create.topics"] = "false";
                        options.StateRecovery = recovery;
                    })
                    .WithPostgreSQL(options =>
                    {
                        options.ConnectionString = _postgres.GetConnectionString();
                        options.StoreNamespace = storeNamespace;
                    }))).Build();
            var app = new ApplicationBuilder(host.Services);
            app.MapStream<string, string>(input.Topic).WithTopologyName(Topology).Into(async (context, _, command) =>
            {
                var store = context.GetTopicStore(Store);
                var live = await store.FindByKeyAsync("live"u8);
                var deleted = await store.FindByKeyAsync("deleted"u8);
                var untouched = await store.FindByKeyAsync("untouched"u8);
                var items = new List<byte[]>();
                await foreach (var item in store.GetItems())
                {
                    items.Add(item);
                }
                events.Enqueue(new Observation(owner, command, context.KafkaContext.StreamTaskId,
                    context.KafkaContext.Partition, live, deleted, untouched, items));
                switch (command)
                {
                    case "seed":
                        await store.AddOrUpdate("live"u8, "one"u8);
                        await store.AddOrUpdate("deleted"u8, "old"u8);
                        await store.AddOrUpdate("untouched"u8, "stable"u8);
                        break;
                    case "update":
                        await store.AddOrUpdate("live"u8, "two"u8);
                        break;
                    case "delete":
                        await store.RemoveAsync("deleted"u8.ToArray());
                        break;
                    case "inspect-and-change":
                        await store.AddOrUpdate("live"u8, "three"u8);
                        await store.RemoveAsync("untouched"u8.ToArray());
                        break;
                }
            });
            return host;
        }

        Task SendAsync(string command) => producer.ProduceAsync(input,
            new Message<string, string> { Key = "command", Value = command });

        Task WaitForOffsetAsync(long expected) => WaitUntilAsync(async () =>
        {
            var offsets = await admin.ListConsumerGroupOffsetsAsync(
                [new ConsumerGroupTopicPartitions(group, [input])],
                new ListConsumerGroupOffsetsOptions { RequestTimeout = TimeSpan.FromSeconds(2) });
            return offsets.Single().Partitions.Single().Offset.Value == expected;
        }, $"committed input offset {expected}");
    }

    private async Task<Dictionary<string, byte[]>> ReadNamespaceAsync(string storeNamespace)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT key, value FROM minimal_kafka.task_streams
            WHERE store_namespace = @namespace AND key IN (@live, @deleted, @untouched)
            """, connection);
        command.Parameters.AddWithValue("namespace", storeNamespace);
        command.Parameters.AddWithValue("live", "live"u8.ToArray());
        command.Parameters.AddWithValue("deleted", "deleted"u8.ToArray());
        command.Parameters.AddWithValue("untouched", "untouched"u8.ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        var values = new Dictionary<string, byte[]>();
        while (await reader.ReadAsync())
        {
            values.Add(Encoding.UTF8.GetString(reader.GetFieldValue<byte[]>(0)), reader.GetFieldValue<byte[]>(1));
        }
        return values;
    }

    private static TopicSpecification Topic(string name, bool compact = false) => new()
    {
        Name = name,
        NumPartitions = 1,
        ReplicationFactor = 1,
        Configs = compact ? new Dictionary<string, string> { ["cleanup.policy"] = "compact" } : []
    };

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private sealed record Observation(string Owner, string Command, StreamTaskId? TaskId, int Partition,
        byte[]? Live, byte[]? Deleted, byte[]? Untouched, List<byte[]> Items);

    private sealed class RunningHost(IHost host) : IAsyncDisposable
    {
        private bool _stopped;

        public Task StartAsync() => host.StartAsync();

        public async Task StopAsync()
        {
            if (!_stopped)
            {
                await host.StopAsync();
                _stopped = true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync();
            }
            finally
            {
                host.Dispose();
            }
        }
    }
}
