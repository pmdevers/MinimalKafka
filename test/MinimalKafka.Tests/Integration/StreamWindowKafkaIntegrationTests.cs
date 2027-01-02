using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using MinimalKafka.Tests.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamWindowKafkaIntegrationTests : IAsyncLifetime
{
    private const string SumTopology = "window-sum";
    private const string JoinTopology = "window-join";
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-window-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task FreshHost_ContinuesWindowsStreamTimeAndJoinBuffersFromChangelog()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var numbers = $"window-numbers-{suffix}";
        var left = $"window-left-{suffix}";
        var right = $"window-right-{suffix}";
        var group = $"window-group-{suffix}";
        var recovery = new StreamStateRecoveryOptions
        {
            Enabled = true,
            ApplicationId = group,
            StoreNames = [StreamWindowing.StateStoreName],
            RestoreTimeout = TimeSpan.FromSeconds(15)
        };
        var sums = new ConcurrentQueue<(long Start, int Sum)>();
        var pairs = new ConcurrentQueue<(string Left, string Right)>();
        var size = TimeSpan.FromSeconds(10);
        // Recent timestamps, aligned to a window start, so that broker retention does not interfere.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var origin = now - (now % 10_000) - 60_000;

        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress()
        }).Build();
        var changelogs = new[] { SumTopology, JoinTopology }.Select(topology =>
            recovery.GetChangelogTopicForNamedTopology(topology, StreamWindowing.StateStoreName));
        await admin.CreateTopicsAsync(new[] { numbers, left, right }
            .Select(name => new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1 })
            .Concat(changelogs.Select(name => new TopicSpecification
            {
                Name = name,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["cleanup.policy"] = "compact" }
            })));
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            Acks = Acks.All
        }).Build();

        using (var first = CreateHost())
        {
            await first.StartAsync();
            await SendAsync(numbers, "1", 1_000);
            await SendAsync(numbers, "2", 12_000);
            await SendAsync(left, "a", 1_000);
            await WaitForOffsetAsync(numbers, 2);
            await WaitForOffsetAsync(left, 1);
            await first.StopAsync();
        }

        using var second = CreateHost();
        await second.StartAsync();
        // Window [0, 10s) closed at stream time 12s; only restored stream time can reject this record.
        await SendAsync(numbers, "100", 2_000);
        await SendAsync(numbers, "4", 13_000);
        await SendAsync(right, "x", 3_000);
        await WaitForOffsetAsync(numbers, 4);
        await WaitForOffsetAsync(right, 1);
        await second.StopAsync();

        Assert.Equal([(origin, 1), (origin + 10_000, 2), (origin + 10_000, 6)], sums);
        Assert.Equal([("a", "x")], pairs);

        IHost CreateHost()
        {
            var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddMinimalKafka(builder => builder
                    .WithGroupId(group)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithConfiguration(options =>
                    {
                        options.Common["bootstrap.servers"] = _kafka.GetBootstrapAddress();
                        options.Consumer["allow.auto.create.topics"] = "false";
                        options.StateRecovery = recovery;
                    })))
                // Registered last, so that it replaces the built-in serializer of the same format.
                .ConfigureServices(services => services.AddSingleton<IKafkaSerializer, HeaderBoundSerializer>())
                .Build();
            var app = new ApplicationBuilder(host.Services);
            app.MapStream<string, string>(numbers)
                .WithTopologyName(SumTopology)
                .Window(size)
                .Aggregate(seed: () => 0, update: (sum, value) => sum + int.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
                .Into((_, window, sum) =>
                {
                    sums.Enqueue((window.Start.ToUnixTimeMilliseconds(), sum));
                    return Task.CompletedTask;
                });
            app.MapStream<string, HeaderText>(left)
                .WithTopologyName(JoinTopology)
                .Join<string, string>(right)
                .OnKey()
                .Within(TimeSpan.FromSeconds(5), grace: TimeSpan.FromSeconds(1))
                .Into((_, _, values) =>
                {
                    pairs.Enqueue((values.Item1.Text, values.Item2));
                    return Task.CompletedTask;
                });
            return host;
        }

        Task SendAsync(string topic, string value, long offsetMilliseconds) => producer.ProduceAsync(topic,
            new Message<string, string>
            {
                Key = "key",
                Value = value,
                Headers = topic == left ? HeaderBoundSerializer.CreateHeaders() : null,
                Timestamp = new Timestamp(origin + offsetMilliseconds, TimestampType.CreateTime)
            });

        async Task WaitForOffsetAsync(string topic, long expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                try
                {
                    var offsets = await admin.ListConsumerGroupOffsetsAsync(
                        [new ConsumerGroupTopicPartitions(group, [new TopicPartition(topic, 0)])],
                        new ListConsumerGroupOffsetsOptions { RequestTimeout = TimeSpan.FromSeconds(5) });
                    if (offsets.Single().Partitions.Single().Offset.Value == expected)
                    {
                        return;
                    }
                }
                catch (KafkaException ex) when (
                    ex.Error.Code == ErrorCode.GroupLoadInProgress ||
                    (ex.Error.Code == ErrorCode.Local_BadMsg &&
                     ex.Error.Reason.Contains("Coordinator load in progress", StringComparison.Ordinal))) { }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }
    }
}