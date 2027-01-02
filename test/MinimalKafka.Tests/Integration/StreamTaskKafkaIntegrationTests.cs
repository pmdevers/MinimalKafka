using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Stream;
using Testcontainers.Kafka;
using System.Collections.Concurrent;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class StreamTaskKafkaIntegrationTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-tests-kafka-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task AssignedPartitionProcessesAndIsRecreatedAfterConsumerLeavesGroup()
    {
        var topic = $"minimalkafka-stream-{Guid.NewGuid():N}";
        var groupId = $"minimalkafka-stream-group-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, new Partition(0));
        var firstProcessed = NewCompletionSource<ProcessedMessage>();
        var reassigned = NewCompletionSource();
        var secondProcessed = NewCompletionSource<ProcessedMessage>();

        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress()
        }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);

        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            Acks = Acks.All
        }).Build();

        using var firstHost = CreateHost(
            topic,
            groupId,
            "first-owner",
            partition,
            _kafka.GetBootstrapAddress(),
            firstProcessed,
            reassigned: null,
            secondProcessed: null);
        await firstHost.StartAsync();

        await ProduceAsync(producer, partition, "before", "first-owner");
        var initial = await firstProcessed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("first-owner", initial.Owner);
        Assert.Equal(partition, initial.Partition);
        Assert.NotNull(initial.TaskId);
        await WaitForCommittedOffsetAsync(admin, groupId, partition);

        var secondOwnerMessages = new ConcurrentQueue<string>();
        using var secondHost = CreateHost(
            topic,
            groupId,
            "second-owner",
            partition,
            _kafka.GetBootstrapAddress(),
            firstProcessed: null,
            reassigned,
            secondProcessed,
            secondOwnerMessages);
        await secondHost.StartAsync();
        await firstHost.StopAsync();

        await reassigned.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ProduceAsync(producer, partition, "after", "second-owner");
        var afterReassignment = await secondProcessed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("second-owner", afterReassignment.Owner);
        Assert.Equal(partition, afterReassignment.Partition);
        Assert.Equal(initial.TaskId, afterReassignment.TaskId);
        Assert.Equal(["after"], secondOwnerMessages);
    }

    private IHost CreateHost(
        string topic,
        string groupId,
        string owner,
        TopicPartition expectedPartition,
        string bootstrapServers,
        TaskCompletionSource<ProcessedMessage>? firstProcessed,
        TaskCompletionSource? reassigned,
        TaskCompletionSource<ProcessedMessage>? secondProcessed,
        ConcurrentQueue<string>? messagesSeen = null)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddMinimalKafka(options =>
                options.WithConfiguration(configuration =>
                    configuration.Common["bootstrap.servers"] = bootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithPartitionsAssignedHandler((_, partitions) =>
                    {
                        if (partitions.Contains(expectedPartition))
                        {
                            reassigned?.TrySetResult();
                        }
                    })))
            .Build();
        var app = new ApplicationBuilder(host.Services);
        app.MapStream<string, string>(topic).Into((context, key, _) =>
        {
            messagesSeen?.Enqueue(key);
            var message = new ProcessedMessage(
                owner,
                new TopicPartition(context.KafkaContext.Topic, context.KafkaContext.Partition),
                context.KafkaContext.StreamTaskId);
            if (key == "before")
            {
                firstProcessed?.TrySetResult(message);
            }
            else if (key == "after")
            {
                secondProcessed?.TrySetResult(message);
            }

            return Task.CompletedTask;
        });
        return host;
    }

    private static async Task WaitForCommittedOffsetAsync(
        IAdminClient admin,
        string groupId,
        TopicPartition partition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var groupOffsets = await admin.ListConsumerGroupOffsetsAsync(
                [new ConsumerGroupTopicPartitions(groupId, [partition])]);
            if (groupOffsets.Single().Partitions.Single().Offset.Value >= 1)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"Consumer group '{groupId}' did not commit offset 1 for '{partition}'.");
    }

    private static Task ProduceAsync(
        IProducer<string, string> producer,
        TopicPartition partition,
        string key,
        string value) =>
        producer.ProduceAsync(
            partition,
            new Message<string, string> { Key = key, Value = value });

    private static TaskCompletionSource NewCompletionSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewCompletionSource<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record ProcessedMessage(string Owner, TopicPartition Partition, StreamTaskId? TaskId);
}

public sealed class KafkaIntegrationFactAttribute : FactAttribute
{
    public KafkaIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MINIMALKAFKA_KAFKA_INTEGRATION") != "1")
        {
            Skip = "Set MINIMALKAFKA_KAFKA_INTEGRATION=1 to run the Kafka-container integration test.";
        }
    }
}
