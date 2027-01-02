using Confluent.Kafka;

namespace MinimalKafka.Hosting;

internal interface IKafkaConsumerFactory
{
    IKafkaConsumer Create(
        Action<List<TopicPartition>> partitionsAssigned,
        Action<List<TopicPartitionOffset>> partitionsRevoked,
        Action<List<TopicPartitionOffset>> partitionsLost);
}
