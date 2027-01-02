using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Runtime;

internal sealed class TopologyTestDriver : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly RecordingProducer _producer = new();

    internal TopologyTestDriver(
        Action<IApplicationBuilder> configureTopology,
        Action<IServiceCollection>? configureServices = null)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IKafkaProducer>(_producer);
        serviceCollection.AddMinimalKafka();
        configureServices?.Invoke(serviceCollection);
        _services = serviceCollection.BuildServiceProvider();

        var app = new ApplicationBuilder(_services);
        configureTopology(app);
        TaskManager = new StreamTaskManager(_services.GetRequiredService<StreamTopologyRegistry>());
    }

    internal StreamTaskManager TaskManager { get; }

    internal string TopologyId =>
        _services.GetRequiredService<StreamTopologyRegistry>().Topologies.Single().Id;

    internal IReadOnlyList<ProducedMessage> ProducedMessages => _producer.Messages;

    internal KafkaContext? LastContext { get; private set; }

    internal void Assign(params TopicPartition[] partitions) => TaskManager.Assign(partitions);

    internal void Release(params TopicPartition[] partitions) => TaskManager.Release(partitions);

    internal async Task<KafkaContext> ProcessAsync<TKey, TValue>(
        string topic,
        int partition,
        TKey key,
        TValue value,
        long offset = 0,
        CancellationToken cancellationToken = default,
        long? timestamp = null)
    {
        var topicPartition = EnsureReady(topic, partition);
        var headers = new KafkaHeaders();
        var keyBytes = await StreamSerialization.SerializeAsync(
            _services, topic, key, headers, null, cancellationToken);
        var valueBytes = await StreamSerialization.SerializeAsync(
            _services, topic, value, headers, null, cancellationToken);
        return await ProcessSerializedAsync(
            topicPartition, keyBytes, valueBytes, offset, headers, cancellationToken, timestamp);
    }

    internal async Task<KafkaContext> ProcessTombstoneAsync<TKey>(
        string topic,
        int partition,
        TKey key,
        long offset = 0,
        CancellationToken cancellationToken = default)
    {
        var topicPartition = EnsureReady(topic, partition);
        var headers = new KafkaHeaders();
        var keyBytes = await StreamSerialization.SerializeAsync(
            _services, topic, key, headers, null, cancellationToken);
        return await ProcessSerializedAsync(
            topicPartition, keyBytes, null, offset, headers, cancellationToken);
    }

    private async Task<KafkaContext> ProcessSerializedAsync(
        TopicPartition topicPartition,
        byte[] keyBytes,
        byte[]? valueBytes,
        long offset,
        KafkaHeaders headers,
        CancellationToken cancellationToken,
        long? timestamp = null)
    {
        var result = new ConsumeResult<byte[], byte[]>
        {
            Topic = topicPartition.Topic,
            Partition = topicPartition.Partition,
            Offset = new Offset(offset),
            Message = new Message<byte[], byte[]>
            {
                Key = keyBytes,
                Value = valueBytes!,
                Headers = headers.AsConfluentHeaders(),
                Timestamp = timestamp is { } time ? new Timestamp(time, TimestampType.CreateTime) : Timestamp.Default
            }
        };
        var context = new KafkaContext(result, _producer, _services, cancellationToken);
        LastContext = context;
        await TaskManager.ProcessAsync(result, context);
        return context;
    }

    private TopicPartition EnsureReady(string topic, int partition)
    {
        var topicPartition = new TopicPartition(topic, new Partition(partition));
        if (!TaskManager.HasSource(topic) || !TaskManager.IsReady(topicPartition))
        {
            throw new InvalidOperationException(
                $"Input partition '{topicPartition}' is not assigned and ready in the topology test driver.");
        }

        return topicPartition;
    }

    internal ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId) =>
        _services.GetRequiredService<IKafkaStoreFactory>().GetStore(storeName, taskId);

    public void Dispose()
    {
        TaskManager.CloseAll();
        _services.Dispose();
    }

    internal sealed record ProducedMessage(string Topic, object? Key, object? Value);

    private sealed class RecordingProducer : IKafkaProducer
    {
        internal List<ProducedMessage> Messages { get; } = [];

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic,
            TKey key,
            TValue value,
            KafkaHeaders? headers = null,
            string? format = null,
            CancellationToken cancellationToken = default)
        {
            Messages.Add(new ProducedMessage(topic, key, value));
            return Task.FromResult(new DeliveryResult<byte[], byte[]>());
        }
    }
}