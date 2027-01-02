using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MinimalKafka.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamJoinKafkaIntegrationTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-join-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task JoinSourcesMoveTogetherToAnotherConsumer()
    {
        var servers = _kafka.GetBootstrapAddress();
        var suffix = Guid.NewGuid().ToString("N");
        var left = new TopicPartition($"minimalkafka-left-{suffix}", 0);
        var right = new TopicPartition($"minimalkafka-right-{suffix}", 0);
        var group = $"minimalkafka-join-{suffix}";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification { Name = left.Topic, NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = right.Topic, NumPartitions = 1, ReplicationFactor = 1 }
        ]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = servers,
            Acks = Acks.All
        }).Build();
        var events = new ConcurrentQueue<JoinEvent>();
        var firstAssignments = new ConcurrentQueue<string>();
        await using var first = new RunningHost(CreateHost(servers, group, "a-first", left, right, events, firstAssignments, NewSignal()));
        await first.StartAsync();
        await WaitUntilAsync(() => firstAssignments.Contains($"assign:{left}") &&
            firstAssignments.Contains($"assign:{right}"), "initial source assignment");
        await ProduceAsync(producer, left, "before", "left-before");
        await WaitUntilAsync(() => events.Any(item => item.Owner == "a-first" && item.Key == "before"),
            "first left input");
        await ProduceAsync(producer, right, "before", "right-before");
        await WaitUntilAsync(() => events.Any(item => item.Owner == "a-first" && item.Right == "right-before"),
            "first join");
        var initial = events.Where(item => item.Owner == "a-first" && item.Key == "before").ToArray();
        Assert.Equal(2, initial.Length);
        Assert.Equal(["left-before", "left-before"], initial.Select(item => item.Left));
        Assert.Null(initial[0].Right);
        Assert.Equal("right-before", initial[1].Right);
        Assert.NotNull(initial[0].TaskId);
        Assert.All(initial, item => Assert.Equal(initial[0].TaskId, item.TaskId));
        await WaitForOffsetAsync(admin, group, left, 1);
        await WaitForOffsetAsync(admin, group, right, 1);

        var secondAssignments = new ConcurrentQueue<string>();
        await using var second = new RunningHost(CreateHost(servers, group, "b-second", left, right, events, secondAssignments, NewSignal()));
        await second.StartAsync();
        await first.StopAsync();
        await WaitUntilAsync(() => secondAssignments.Contains($"assign:{left}") &&
            secondAssignments.Contains($"assign:{right}"), "reassigned sources");
        await ProduceAsync(producer, left, "after", "left-after");
        await WaitUntilAsync(() => events.Any(item => item.Owner == "b-second" && item.Key == "after"),
            "second left input");
        await ProduceAsync(producer, right, "after", "right-after");
        await WaitUntilAsync(() => events.Any(item => item.Owner == "b-second" && item.Right == "right-after"),
            "second join");
        var reassigned = events.Where(item => item.Owner == "b-second" && item.Key == "after").ToArray();
        Assert.Equal(2, reassigned.Length);
        Assert.Equal("left-after", reassigned[1].Left);
        Assert.Equal("right-after", reassigned[1].Right);
        Assert.All(reassigned, item =>
        {
            Assert.Equal(initial[0].TaskId, item.TaskId);
            Assert.Equal(0, item.Partition);
        });
        Assert.DoesNotContain(events, item => item.Owner == "b-second" && item.Key == "before");
        Assert.Contains($"revoke:{left}", firstAssignments);
        Assert.Contains($"revoke:{right}", firstAssignments);
        await WaitForOffsetAsync(admin, group, left, 2);
        await WaitForOffsetAsync(admin, group, right, 2);
        await second.StopAsync();
    }

    [KafkaIntegrationFact]
    public async Task SplitJoinInputIsDeferredThenReplayedAndTasksReassigned()
    {
        var servers = _kafka.GetBootstrapAddress();
        var suffix = Guid.NewGuid().ToString("N");
        var left = new TopicPartition($"minimalkafka-left-{suffix}", 0);
        var right = new TopicPartition($"minimalkafka-right-{suffix}", 0);
        var group = $"minimalkafka-join-{suffix}";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification { Name = left.Topic, NumPartitions = 1, ReplicationFactor = 1 },
            new TopicSpecification { Name = right.Topic, NumPartitions = 1, ReplicationFactor = 1 }
        ]);
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = servers,
            Acks = Acks.All
        }).Build();

        var blockerAssigned = NewSignal();
        var blockerAssignments = 0;
        using var blockerStop = new CancellationTokenSource();
        var blocker = Task.Run(() =>
        {
            using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
            {
                BootstrapServers = servers,
                GroupId = group,
                GroupInstanceId = "a-blocker",
                PartitionAssignmentStrategy = PartitionAssignmentStrategy.Range,
                EnableAutoCommit = false,
                SessionTimeoutMs = 6000,
                HeartbeatIntervalMs = 2000
            }).SetPartitionsAssignedHandler((_, partitions) =>
            {
                if (partitions.Contains(right))
                {
                    Interlocked.Increment(ref blockerAssignments);
                    blockerAssigned.TrySetResult();
                }
            }).Build();
            try
            {
                consumer.Subscribe(right.Topic);
                while (!blockerStop.IsCancellationRequested)
                {
                    consumer.Consume(TimeSpan.FromMilliseconds(100));
                }
            }
            finally
            {
                consumer.Close();
            }
        });

        try
        {
            await blockerAssigned.Task.WaitAsync(TimeSpan.FromSeconds(45));
            var events = new ConcurrentQueue<JoinEvent>();
            var firstAssignments = new ConcurrentQueue<string>();
            var deferred = NewSignal();
            await using var first = new RunningHost(CreateHost(servers, group, "z-first", left, right, events, firstAssignments, deferred));
            await first.StartAsync();
            await WaitUntilAsync(() => firstAssignments.Contains($"assign:{left}") &&
                Volatile.Read(ref blockerAssignments) >= 2,
                "split assignment");
            Assert.DoesNotContain($"assign:{right}", firstAssignments);

            await ProduceAsync(producer, left, "before", "left-before");
            await deferred.Task.WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Empty(events);
            var offsets = await admin.ListConsumerGroupOffsetsAsync(
                [new ConsumerGroupTopicPartitions(group, [left])]);
            Assert.True(offsets.Single().Partitions.Single().Offset.Value < 1);

            blockerStop.Cancel();
            await blocker.WaitAsync(TimeSpan.FromSeconds(45));
            await WaitUntilAsync(() => firstAssignments.Contains($"assign:{right}"),
                "first owner receiving the missing partition");
            await WaitUntilAsync(() => events.Any(item => item.Owner == "z-first" && item.Key == "before"),
                "deferred input replay");
            Assert.Single(events, item => item.Owner == "z-first" && item.Key == "before");
            await ProduceAsync(producer, right, "before", "right-before");
            await WaitUntilAsync(() => events.Any(item => item.Owner == "z-first" &&
                item.Key == "before" && item.Right == "right-before"), "first join");
            var firstJoin = events.Single(item => item.Owner == "z-first" && item.Key == "before" &&
                item.Right == "right-before");
            Assert.Equal("left-before", firstJoin.Left);
            Assert.Equal(0, firstJoin.Partition);
            Assert.NotNull(firstJoin.TaskId);
            await WaitForOffsetAsync(admin, group, left, 1);
            await WaitForOffsetAsync(admin, group, right, 1);

            var secondAssignments = new ConcurrentQueue<string>();
            await using var second = new RunningHost(CreateHost(servers, group, "y-second", left, right, events, secondAssignments, NewSignal()));
            await second.StartAsync();
            await first.StopAsync();
            await WaitUntilAsync(() => secondAssignments.Contains($"assign:{left}") &&
                secondAssignments.Contains($"assign:{right}"), "second owner assignment");
            await ProduceAsync(producer, left, "after", "left-after");
            await ProduceAsync(producer, right, "after", "right-after");
            await WaitUntilAsync(() => events.Any(item => item.Owner == "y-second" &&
                item.Key == "after" && item.Left == "left-after" && item.Right == "right-after"), "reassigned join");
            var secondJoin = events.Single(item => item.Owner == "y-second" && item.Key == "after" &&
                item.Left == "left-after" && item.Right == "right-after");
            Assert.Equal(firstJoin.TaskId, secondJoin.TaskId);
            Assert.Equal(0, secondJoin.Partition);
            Assert.DoesNotContain(events, item => item.Owner == "y-second" && item.Key == "before");
            Assert.Contains($"revoke:{left}", firstAssignments);
            Assert.Contains($"revoke:{right}", firstAssignments);
            await WaitForOffsetAsync(admin, group, left, 2);
            await WaitForOffsetAsync(admin, group, right, 2);
            await second.StopAsync();
        }
        finally
        {
            blockerStop.Cancel();
            await blocker.WaitAsync(TimeSpan.FromSeconds(45));
        }
    }

    private static IHost CreateHost(
        string servers, string group, string owner, TopicPartition left, TopicPartition right,
        ConcurrentQueue<JoinEvent> events, ConcurrentQueue<string> assignments, TaskCompletionSource deferred)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new DeferredLogProvider(deferred)))
            .ConfigureServices(services => services.AddMinimalKafka(options =>
                options.WithConfiguration(configuration =>
                    {
                        configuration.Common["bootstrap.servers"] = servers;
                        configuration.Consumer["group.instance.id"] = owner;
                        configuration.Consumer["partition.assignment.strategy"] = "range";
                        configuration.Consumer["session.timeout.ms"] = "6000";
                        configuration.Consumer["heartbeat.interval.ms"] = "2000";
                    })
                    .WithGroupId(group)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithPartitionsAssignedHandler((_, partitions) =>
                    {
                        foreach (var partition in partitions)
                        {
                            assignments.Enqueue($"assign:{partition}");
                        }
                    })
                    .WithPartitionsRevokedHandler((_, partitions) =>
                    {
                        foreach (var partition in partitions)
                        {
                            assignments.Enqueue($"revoke:{partition.TopicPartition}");
                        }
                    })))
            .Build();
        var app = new ApplicationBuilder(host.Services);
        app.MapStream<string, string>(left.Topic).Join<string, string>(right.Topic).OnKey()
            .Into((context, key, value) =>
            {
                events.Enqueue(new JoinEvent(owner, key, value.Item1, value.Item2,
                    context.KafkaContext.Partition, context.KafkaContext.StreamTaskId));
                return Task.CompletedTask;
            });
        return host;
    }

    private static Task ProduceAsync(IProducer<string, string> producer, TopicPartition partition, string key, string value) =>
        producer.ProduceAsync(partition, new Message<string, string> { Key = key, Value = value });

    private static async Task WaitForOffsetAsync(IAdminClient admin, string group, TopicPartition partition, long expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            var offsets = await admin.ListConsumerGroupOffsetsAsync(
                [new ConsumerGroupTopicPartitions(group, [partition])]);
            if (offsets.Single().Partitions.Single().Offset.Value >= expected)
            {
                return;
            }
            await Task.Delay(100);
        }
        throw new TimeoutException($"Offset {expected} was not committed for {partition}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }
            await Task.Delay(100);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record JoinEvent(string Owner, string Key, string? Left, string? Right, int Partition, StreamTaskId? TaskId);

    private sealed class RunningHost(IHost host) : IAsyncDisposable
    {
        public Task StartAsync() => host.StartAsync();
        public Task StopAsync() => host.StopAsync();

        public async ValueTask DisposeAsync()
        {
            try
            {
                await host.StopAsync();
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    private sealed class DeferredLogProvider(TaskCompletionSource deferred) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new DeferredLogger(deferred);
        public void Dispose() { }
    }

    private sealed class DeferredLogger(TaskCompletionSource deferred) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("until all co-partitioned stream sources are assigned", StringComparison.Ordinal))
            {
                deferred.TrySetResult();
            }
        }
    }
}
