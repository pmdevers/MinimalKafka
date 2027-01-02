using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Hosting;
using MinimalKafka.Middleware.Resilience;
using MinimalKafka.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamStateRecoveryKafkaTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-state-recovery-{Guid.NewGuid():N}").Build();
    private readonly Dictionary<IHost, TaskCompletionSource> _assignments = [];

    public Task InitializeAsync() => _kafka.StartAsync();
    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task Restart_RestoresDynamicStore_RetryAndDeadLetterRollBack_TombstoneSurvivesAnotherRestart()
    {
        var input = $"state-input-{Guid.NewGuid():N}";
        var group = $"state-group-{Guid.NewGuid():N}";
        var options = RecoveryOptions(input, group);
        using var admin = CreateAdmin();
        await ProvisionAsync(admin, input, options);
        using var producer = CreateProducer();
        var seen = new ConcurrentQueue<string?>();
        var attempts = 0;
        using (var host = CreateHost(input, group, options, async (context, _, command) =>
        {
            var store = context.GetTopicStore("dynamic");
            var before = await store.FindByKeyAsync("key"u8);
            if (command == "upsert")
            {
                await store.AddOrUpdate("key"u8, "one"u8);
            }
            else if (command == "retry")
            {
                Assert.Equal("one"u8.ToArray(), before);
                await store.AddOrUpdate("key"u8, "two"u8);
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    throw new InvalidOperationException("retry mutation");
                }
            }
            else if (command == "poison")
            {
                Assert.Equal("two"u8.ToArray(), before);
                await store.RemoveAsync("key"u8.ToArray());
                throw new InvalidOperationException("DLQ mutation");
            }
        }))
        {
            await StartAssignedAsync(host);
            await SendAsync(producer, input, "upsert");
            await WaitForOffsetAsync(admin, group, input, 1);
            await SendAsync(producer, input, "retry");
            await WaitForOffsetAsync(admin, group, input, 2);
            await SendAsync(producer, input, "poison");
            await WaitForOffsetAsync(admin, group, input, 3);
            await host.StopAsync();
        }
        Assert.Equal(2, attempts);

        using (var host = CreateHost(input, group, options, async (context, _, command) =>
        {
            var store = context.GetTopicStore("dynamic");
            var value = await store.FindByKeyAsync("key"u8);
            seen.Enqueue(value is null ? null : System.Text.Encoding.UTF8.GetString(value));
            if (command == "delete")
            {
                await store.RemoveAsync("key"u8.ToArray());
            }
        }))
        {
            await StartAssignedAsync(host);
            await SendAsync(producer, input, "delete");
            await WaitForOffsetAsync(admin, group, input, 4);
            await host.StopAsync();
        }
        Assert.Equal(new[] { "two" }, seen.ToArray());
        seen.Clear();
        using (var host = CreateHost(input, group, options, async (context, _, _) =>
        {
            var value = await context.GetTopicStore("dynamic").FindByKeyAsync("key"u8);
            seen.Enqueue(value is null ? null : System.Text.Encoding.UTF8.GetString(value));
        }))
        {
            await StartAssignedAsync(host);
            await SendAsync(producer, input, "inspect");
            await WaitForOffsetAsync(admin, group, input, 5);
            await host.StopAsync();
        }
        Assert.Equal(new string?[] { null }, seen.ToArray());
    }

    [KafkaIntegrationFact]
    public async Task MissingOrRecreatedChangelog_StopsWithoutAdvancingInput()
    {
        var input = $"state-input-{Guid.NewGuid():N}";
        var group = $"state-group-{Guid.NewGuid():N}";
        var options = RecoveryOptions(input, group);
        using var admin = CreateAdmin();
        await ProvisionAsync(admin, input, options);
        using var producer = CreateProducer();
        using (var host = CreateHost(input, group, options, async (context, _, _) =>
            await context.GetTopicStore("dynamic").AddOrUpdate("key"u8, "value"u8)))
        {
            await StartAssignedAsync(host);
            await SendAsync(producer, input, "first");
            await WaitForOffsetAsync(admin, group, input, 1);
            await host.StopAsync();
        }
        var changelog = options.GetChangelogTopicForNamedTopology("state-test", "dynamic");
        await admin.DeleteTopicsAsync([changelog]);
        await WaitForDeletionAsync(admin, changelog);
        await RecreateAsync(admin, changelog);
        var invoked = false;
        using (var host = CreateHost(input, group, options, (_, _, _) =>
        {
            invoked = true;
            return Task.CompletedTask;
        }, rewind: true))
        {
            await StartAssignedAsync(host);
            await SendAsync(producer, input, "second");
            var background = host.Services.GetServices<IHostedService>().OfType<KafkaConsumerBackgroundService>().Single();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await background.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.Contains("offset '0'", error.Message);
            Assert.Contains("complete checkpoint", Assert.IsType<StreamStateException>(error.InnerException).Message);
            Assert.False(invoked);
            Assert.Equal(1, await CommittedOffsetAsync(admin, group, input));
            await host.StopAsync();
        }

        await admin.DeleteTopicsAsync([changelog]);
        await WaitForDeletionAsync(admin, changelog);
        using (var host = CreateHost(input, group, options, (_, _, _) => Task.CompletedTask))
        {
            await StartAssignedAsync(host);
            var background = host.Services.GetServices<IHostedService>().OfType<KafkaConsumerBackgroundService>().Single();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await background.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(45)));
            Assert.IsType<StreamStateException>(error.InnerException);
            Assert.Equal(1, await CommittedOffsetAsync(admin, group, input));
            await host.StopAsync();
        }
    }

    private IHost CreateHost(string input, string group, StreamStateRecoveryOptions recovery,
        Func<StreamContext, string, string, Task> handler, bool rewind = false)
    {
        var assigned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IConsumer<byte[], byte[]>? rawConsumer = null;
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options => options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
                services.AddMinimalKafka(builder => builder
                    .WithGroupId(group)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithPartitionsAssignedHandler((client, _) =>
                    {
                        rawConsumer = (IConsumer<byte[], byte[]>)client;
                        assigned.TrySetResult();
                    })
                    .WithConfiguration(options =>
                    {
                        options.Common["bootstrap.servers"] = _kafka.GetBootstrapAddress();
                        options.StateRecovery = recovery;
                        options.Consumer["allow.auto.create.topics"] = "false";
                    }));
                if (rewind)
                {
                    services.AddSingleton<IKafkaConsumerFactory>(provider => new RewindingConsumerFactory(
                        ActivatorUtilities.CreateInstance<DefaultKafkaConsumerFactory>(provider),
                        () => rawConsumer!.Seek(new TopicPartitionOffset(input, 0, 0))));
                }
            }).Build();
        var app = new ApplicationBuilder(host.Services);
        app.MapStream<string, string>(input).WithTopologyName("state-test").Into(handler);
        app.MapTopic(input, () => Task.CompletedTask).WithDeadLetter(input + "-errors").WithRetry(options =>
        {
            options.MaxAttempts = 2;
            options.Delay = TimeSpan.Zero;
        });
        _assignments.Add(host, assigned);
        return host;
    }

    private async Task StartAssignedAsync(IHost host)
    {
        await host.StartAsync();
        await _assignments[host].Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private sealed class RewindingConsumerFactory(IKafkaConsumerFactory local, Action rewind) : IKafkaConsumerFactory
    {
        public IKafkaConsumer Create(Action<List<TopicPartition>> assigned,
            Action<List<TopicPartitionOffset>> revoked, Action<List<TopicPartitionOffset>> lost) =>
            new RewindingConsumer(local.Create(assigned, revoked, lost), rewind);
    }

    private sealed class RewindingConsumer(IKafkaConsumer local, Action rewind) : IKafkaConsumer
    {
        private bool _rewound;
        public void Subscribe(IEnumerable<string> topics) => local.Subscribe(topics);
        public ConsumeResult<byte[], byte[]>? Consume(TimeSpan timeout)
        {
            var result = local.Consume(timeout);
            if (result is not null && !_rewound)
            {
                _rewound = true;
                rewind();
                return local.Consume(timeout);
            }
            return result;
        }
        public void Commit(ConsumeResult<byte[], byte[]> result) => local.Commit(result);
        public IConsumerGroupMetadata GroupMetadata => local.GroupMetadata;
        public IReadOnlyList<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) =>
            local.Committed(partitions, timeout);
        public void Resume(TopicPartition partition) => local.Resume(partition);
        public void Defer(TopicPartitionOffset offset) => local.Defer(offset);
        public void Close() => local.Close();
        public void Dispose() => local.Dispose();
    }

    private static StreamStateRecoveryOptions RecoveryOptions(string input, string group) => new()
    {
        Enabled = true, ApplicationId = group, StoreNames = [input, "dynamic"], RestoreTimeout = TimeSpan.FromSeconds(10)
    };

    private static async Task ProvisionAsync(IAdminClient admin, string input, StreamStateRecoveryOptions recovery)
    {
        await admin.CreateTopicsAsync(new[] { Topic(input), Topic(input + "-errors") }.Concat(
            recovery.StoreNames.Select(name => Topic(recovery.GetChangelogTopicForNamedTopology("state-test", name), compact: true))));
    }

    private static TopicSpecification Topic(string name, bool compact = false) => new()
    {
        Name = name, NumPartitions = 1, ReplicationFactor = 1,
        Configs = compact ? new Dictionary<string, string> { ["cleanup.policy"] = "compact" } : []
    };

    private IAdminClient CreateAdmin() => new AdminClientBuilder(new AdminClientConfig
    {
        BootstrapServers = _kafka.GetBootstrapAddress()
    }).Build();

    private IProducer<string, string> CreateProducer() => new ProducerBuilder<string, string>(new ProducerConfig
    {
        BootstrapServers = _kafka.GetBootstrapAddress(), Acks = Acks.All
    }).Build();

    private static Task SendAsync(IProducer<string, string> producer, string input, string value) =>
        producer.ProduceAsync(new TopicPartition(input, 0), new Message<string, string> { Key = "key", Value = value });

    private static async Task<long> CommittedOffsetAsync(IAdminClient admin, string group, string input) =>
        (await admin.ListConsumerGroupOffsetsAsync(
            [new ConsumerGroupTopicPartitions(group, [new TopicPartition(input, 0)])],
            new ListConsumerGroupOffsetsOptions { RequestTimeout = TimeSpan.FromSeconds(2) })).Single().Partitions.Single().Offset.Value;

    private static async Task WaitForOffsetAsync(IAdminClient admin, string group, string input, long offset)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await CommittedOffsetAsync(admin, group, input) >= offset)
                {
                    return;
                }
            }
            catch (KafkaException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Group '{group}' did not commit {input}@{offset}.");
    }

    private static async Task WaitForDeletionAsync(IAdminClient admin, string topic)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (admin.GetMetadata(TimeSpan.FromSeconds(2)).Topics.All(item => item.Topic != topic))
            {
                return;
            }
            await Task.Delay(200);
        }
        throw new TimeoutException($"Topic '{topic}' was not deleted.");
    }

    private static async Task RecreateAsync(IAdminClient admin, string topic)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await admin.CreateTopicsAsync([Topic(topic, compact: true)]);
                return;
            }
            catch (CreateTopicsException exception) when (exception.Results.All(result => result.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                await Task.Delay(200);
            }
        }
        throw new TimeoutException($"Topic '{topic}' was still marked for deletion.");
    }
}
