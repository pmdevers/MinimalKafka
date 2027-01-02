using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using MinimalKafka.Producing;

namespace MinimalKafka.Hosting;

internal interface IKafkaTransaction : IDisposable
{
    IKafkaProducer Producer { get; }

    void Begin();

    void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result);

    void Abort();

    void Restart();

    Task ProduceStateAsync(TopicPartition partition, byte[] key, byte[]? value, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This transaction does not support stream state changelogs.");
}

internal interface IKafkaTransactionFactory
{
    IKafkaTransaction Create(TopicPartition topicPartition);
}

internal interface IKafkaTransactionalClient : IDisposable
{
    void Begin();

    void SendOffsets(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout);

    void Commit(TimeSpan timeout);

    void Abort(TimeSpan timeout);

    void Flush(TimeSpan timeout);

    Task ProduceStateAsync(TopicPartition partition, byte[] key, byte[]? value, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This transactional client does not support stream state changelogs.");
}

internal sealed class KafkaTransactionFactory(
    IKafkaProducerFactory producerFactory,
    IKafkaProducer producer,
    IOptions<KafkaOptions> options) : IKafkaTransactionFactory
{
    private readonly KafkaOptions _options = options.Value;

    public IKafkaTransaction Create(TopicPartition topicPartition)
    {
        if (producer is not KafkaMessageProducer messageProducer)
        {
            throw new InvalidOperationException(
                "Kafka stream transactions require the default IKafkaProducer implementation; custom producer registrations are not supported.");
        }

        var groupId = _options.CreateConsumerConfig().GroupId;
        if (string.IsNullOrWhiteSpace(groupId))
        {
            throw new InvalidOperationException("Kafka transactions require a configured consumer group ID for producer fencing.");
        }

        var transactionProducer = producerFactory.CreateTransactional(CreateTransactionalId(groupId, topicPartition));
        return new KafkaTransaction(
            new KafkaTransactionalClient(transactionProducer),
            messageProducer.CreateTransactionalProducer(transactionProducer));
    }

    internal static string CreateTransactionalId(string groupId, TopicPartition topicPartition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(topicPartition);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicPartition.Topic);
        ArgumentOutOfRangeException.ThrowIfNegative(topicPartition.Partition.Value);

        var group = Encoding.UTF8.GetBytes(groupId);
        var topic = Encoding.UTF8.GetBytes(topicPartition.Topic);
        var bytes = new byte[sizeof(int) + group.Length + sizeof(int) + topic.Length + sizeof(int)];
        var offset = 0;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), group.Length);
        offset += sizeof(int);
        group.CopyTo(bytes, offset);
        offset += group.Length;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), topic.Length);
        offset += sizeof(int);
        topic.CopyTo(bytes, offset);
        offset += topic.Length;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), topicPartition.Partition.Value);

        return $"MinimalKafka-{Convert.ToHexString(SHA256.HashData(bytes))}";
    }
}

internal sealed class KafkaTransaction(
    IKafkaTransactionalClient producer,
    IKafkaProducer transactionalProducer) : IKafkaTransaction
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    public IKafkaProducer Producer { get; } = transactionalProducer;

    public void Begin() => producer.Begin();

    public void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result)
    {
        producer.SendOffsets(
            [new TopicPartitionOffset(result.TopicPartition, new Offset(result.Offset.Value + 1))],
            consumer.GroupMetadata,
            _timeout);
        producer.Commit(_timeout);
    }

    public void Abort() => producer.Abort(_timeout);

    public Task ProduceStateAsync(TopicPartition partition, byte[] key, byte[]? value, CancellationToken cancellationToken) =>
        producer.ProduceStateAsync(partition, key, value, cancellationToken);

    public void Restart()
    {
        Abort();
        Begin();
    }

    public void Dispose()
    {
        try
        {
            producer.Flush(_timeout);
        }
        finally
        {
            producer.Dispose();
        }
    }
}

internal sealed class KafkaTransactionalClient(IProducer<byte[], byte[]> producer) : IKafkaTransactionalClient
{
    public Task ProduceStateAsync(TopicPartition partition, byte[] key, byte[]? value, CancellationToken cancellationToken) =>
        Stream.KafkaTaskChangelog.ProduceAsync(producer, partition, key, value, cancellationToken);

    public void Begin() => producer.BeginTransaction();

    public void SendOffsets(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        producer.SendOffsetsToTransaction(offsets, groupMetadata, timeout);

    public void Commit(TimeSpan timeout) => producer.CommitTransaction(timeout);

    public void Abort(TimeSpan timeout) => producer.AbortTransaction(timeout);

    public void Flush(TimeSpan timeout) => producer.Flush(timeout);

    public void Dispose() => producer.Dispose();
}
