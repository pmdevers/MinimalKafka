using Confluent.Kafka;
using MinimalKafka.Producing;

namespace MinimalKafka.Hosting;

internal interface IKafkaTransaction : IDisposable
{
    IKafkaProducer Producer { get; }

    void Begin();

    void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result);

    void Abort();

    void Restart();
}

internal interface IKafkaTransactionFactory
{
    IKafkaTransaction Create();
}

internal interface IKafkaTransactionalClient : IDisposable
{
    void Begin();

    void SendOffsets(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout);

    void Commit(TimeSpan timeout);

    void Abort(TimeSpan timeout);

    void Flush(TimeSpan timeout);
}

internal sealed class KafkaTransactionFactory(
    IKafkaProducerFactory producerFactory,
    IKafkaProducer producer) : IKafkaTransactionFactory
{
    public IKafkaTransaction Create()
    {
        if (producer is not KafkaMessageProducer messageProducer)
        {
            throw new InvalidOperationException(
                "Kafka stream transactions require the default IKafkaProducer implementation; custom producer registrations are not supported.");
        }

        var transactionProducer = producerFactory.CreateTransactional();
        return new KafkaTransaction(
            new KafkaTransactionalClient(transactionProducer),
            messageProducer.CreateTransactionalProducer(transactionProducer));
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
    public void Begin() => producer.BeginTransaction();

    public void SendOffsets(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout) =>
        producer.SendOffsetsToTransaction(offsets, groupMetadata, timeout);

    public void Commit(TimeSpan timeout) => producer.CommitTransaction(timeout);

    public void Abort(TimeSpan timeout) => producer.AbortTransaction(timeout);

    public void Flush(TimeSpan timeout) => producer.Flush(timeout);

    public void Dispose() => producer.Dispose();
}
