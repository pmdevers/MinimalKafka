using Confluent.Kafka;

namespace MinimalKafka.Producing;

internal interface IKafkaProducerFactory
{
    IProducer<byte[], byte[]> Create();

    IProducer<byte[], byte[]> CreateTransactional() =>
        throw new NotSupportedException("This producer factory does not support Kafka transactions.");
}
