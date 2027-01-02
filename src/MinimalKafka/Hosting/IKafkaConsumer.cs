using Confluent.Kafka;

namespace MinimalKafka.Hosting;

internal interface IKafkaConsumer : IDisposable
{
    void Subscribe(IEnumerable<string> topics);

    ConsumeResult<byte[], byte[]>? Consume(TimeSpan timeout);

    void Commit(ConsumeResult<byte[], byte[]> result);

    /// <summary>Pauses the partition and rewinds it so the message at the offset is delivered again.</summary>
    void Defer(TopicPartitionOffset offset) =>
        throw new NotSupportedException("This consumer cannot defer messages.");

    void Resume(TopicPartition partition) =>
        throw new NotSupportedException("This consumer cannot resume partitions.");

    IConsumerGroupMetadata GroupMetadata =>
        throw new NotSupportedException("This consumer does not expose group metadata for Kafka transactions.");

    IReadOnlyList<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) =>
        throw new NotSupportedException("This consumer does not expose committed offsets for state recovery.");

    void Close();
}