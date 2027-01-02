using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Hosting;
using MinimalKafka.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamStateTransactionFaultKafkaIntegrationTests : IAsyncLifetime
{
    private const string Topology = "state-transaction-fault";
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-state-fault-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task OwnerStalledInTransaction_IsEvictedAndFencedWithoutLeakingStateOrOutput()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var input = new TopicPartition($"state-fault-input-{suffix}", 0);
        var output = $"state-fault-output-{suffix}";
        var group = $"state-fault-group-{suffix}";
        var recovery = new StreamStateRecoveryOptions
        {
            Enabled = true,
            ApplicationId = group,
            StoreNames = [input.Topic, "state"],
            RestoreTimeout = TimeSpan.FromSeconds(20)
        };
        var oldAssigned = NewSignal();
        var successorAssigned = NewSignal();
        var faultAttemptStaged = NewSignal();
        var allowOldCommit = NewSignal();
        var successorObserved = NewSignal<Observation>();
        var observations = new ConcurrentQueue<Observation>();

        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress()
        }).Build();
        await admin.CreateTopicsAsync(
        [
            Topic(input.Topic),
            Topic(output),
            .. recovery.StoreNames.Select(name => Topic(
                recovery.GetChangelogTopicForNamedTopology(Topology, name), compact: true))
        ]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            Acks = Acks.All
        }).Build();

        await using var oldHost = new RunningHost(CreateHost("old-owner", oldAssigned, async (context, command) =>
        {
            var store = context.GetTopicStore("state");
            if (command == "seed")
            {
                await store.AddOrUpdate("stable"u8, "committed"u8);
                await context.ProduceAsync(output, "seed-output", "committed");
                return;
            }

            if (command == "fault")
            {
                await store.AddOrUpdate("stable"u8, "uncommitted"u8);
                await store.AddOrUpdate("leaked"u8, "uncommitted"u8);
                await context.ProduceAsync(output, "fault-output", "must-not-appear");
                faultAttemptStaged.TrySetResult();
                await allowOldCommit.Task.WaitAsync(context.CancellationToken);
                return;
            }
        }));
        await oldHost.StartAsync();
        await WaitForAssignmentAsync(oldAssigned, oldHost.BackgroundService.ExecuteTask!, "old owner");

        await SendAsync("seed");
        await WaitForOffsetAsync(1);
        await SendAsync("fault");
        await faultAttemptStaged.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var successorHost = new RunningHost(CreateHost("successor", successorAssigned, async (context, command) =>
        {
            var store = context.GetTopicStore("state");
            var observation = new Observation(
                await store.FindByKeyAsync("stable"u8),
                await store.FindByKeyAsync("leaked"u8));
            observations.Enqueue(observation);
            successorObserved.TrySetResult(observation);

            await store.AddOrUpdate("stable"u8, "successor-committed"u8);
            await context.ProduceAsync(output, "successor-output", command);
        }));
        await successorHost.StartAsync();
        await WaitForAssignmentAsync(successorAssigned, successorHost.BackgroundService.ExecuteTask!, "successor");

        var observed = await successorObserved.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.Equal("committed"u8.ToArray(), observed.Stable);
        Assert.Null(observed.Leaked);
        await WaitForOffsetAsync(2);

        allowOldCommit.TrySetResult();
        var oldBackground = oldHost.BackgroundService;
        var oldFailure = await Record.ExceptionAsync(() =>
            oldBackground.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.IsAssignableFrom<KafkaException>(oldFailure);

        var visibleOutput = await ReadCommittedOutputAsync(output);
        Assert.Equal(new[] { "committed", "fault" }, visibleOutput);
        Assert.DoesNotContain(visibleOutput, value => value == "must-not-appear");
        var observedOnce = Assert.Single(observations);
        Assert.Equal("committed"u8.ToArray(), observedOnce.Stable);
        Assert.Null(observedOnce.Leaked);
        Assert.Equal(2, await CommittedOffsetAsync());

        await successorHost.StopAsync();
        await oldHost.StopAsync();

        Task SendAsync(string value) => producer.ProduceAsync(input,
            new Message<string, string> { Key = "command", Value = value });

        Task WaitForOffsetAsync(long expected) => WaitUntilAsync(async () =>
        {
            return await CommittedOffsetAsync() == expected;
        }, $"input offset {expected}");

        async Task<long> CommittedOffsetAsync()
        {
            var offsets = await admin.ListConsumerGroupOffsetsAsync(
                [new ConsumerGroupTopicPartitions(group, [input])],
                new ListConsumerGroupOffsetsOptions { RequestTimeout = TimeSpan.FromSeconds(2) });
            return offsets.Single().Partitions.Single().Offset.Value;
        }

        async Task<IReadOnlyList<string>> ReadCommittedOutputAsync(string topic)
        {
            using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
            {
                BootstrapServers = _kafka.GetBootstrapAddress(),
                GroupId = $"state-fault-reader-{Guid.NewGuid():N}",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false,
                IsolationLevel = IsolationLevel.ReadCommitted,
                EnablePartitionEof = true
            }).Build();
            consumer.Assign(new TopicPartitionOffset(topic, 0, Offset.Beginning));
            var values = new List<string>();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                var result = consumer.Consume(TimeSpan.FromSeconds(1));
                if (result is null)
                {
                    continue;
                }

                if (result.IsPartitionEOF)
                {
                    return values;
                }

                values.Add(result.Message.Value);
            }

            throw new TimeoutException("Read-committed output did not reach partition EOF.");
        }

        IHost CreateHost(string owner, TaskCompletionSource assigned,
            Func<StreamContext, string, Task> handler)
        {
            var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    services.Configure<HostOptions>(options =>
                        options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
                    services.AddMinimalKafka(builder => builder
                        .WithGroupId(group)
                        .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                        .WithConfiguration(options =>
                        {
                            options.Common["bootstrap.servers"] = _kafka.GetBootstrapAddress();
                            options.StateRecovery = recovery;
                            options.Consumer["allow.auto.create.topics"] = "false";
                            options.Consumer["max.poll.interval.ms"] = "10000";
                            options.Consumer["session.timeout.ms"] = "6000";
                            options.Consumer["heartbeat.interval.ms"] = "1000";
                        })
                        .WithPartitionsAssignedHandler((_, partitions) =>
                        {
                            if (partitions.Contains(input))
                            {
                                assigned.TrySetResult();
                            }
                        }));
                }).Build();
            var app = new ApplicationBuilder(host.Services);
            app.MapStream<string, string>(input.Topic)
                .WithTopologyName(Topology)
                .Into((context, _, command) => handler(context, command));
            return host;
        }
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

    private static TaskCompletionSource<T> NewSignal<T>() =>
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

    private static async Task WaitForAssignmentAsync(
        TaskCompletionSource assigned,
        Task backgroundTask,
        string owner)
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(45));
        var completed = await Task.WhenAny(assigned.Task, backgroundTask, timeout);
        if (completed == assigned.Task)
        {
            await assigned.Task;
            return;
        }

        if (completed == backgroundTask)
        {
            await backgroundTask;
        }

        throw new TimeoutException($"Timed out waiting for {owner} to receive its Kafka partition.");
    }

    private sealed record Observation(byte[]? Stable, byte[]? Leaked);

    private sealed class RunningHost(IHost host) : IAsyncDisposable
    {
        private bool _stopped;

        internal Task StartAsync() => host.StartAsync();
        internal KafkaConsumerBackgroundService BackgroundService =>
            host.Services.GetServices<IHostedService>().OfType<KafkaConsumerBackgroundService>().Single();

        internal async Task StopAsync()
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
