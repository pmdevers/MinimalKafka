using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using MinimalKafka.Hosting;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class KafkaTransactionFencingKafkaTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-fencing-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task SuccessorProducer_FencesPriorProducerForSameGroupAndInputPartition()
    {
        var servers = _kafka.GetBootstrapAddress();
        var inputPartition = new TopicPartition($"minimalkafka-fencing-{Guid.NewGuid():N}", 0);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification
            {
                Name = inputPartition.Topic,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);

        var transactionalId = KafkaTransactionFactory.CreateTransactionalId("fencing-group", inputPartition);
        using var priorProducer = CreateProducer(servers, transactionalId);
        priorProducer.InitTransactions(TimeSpan.FromSeconds(30));
        priorProducer.BeginTransaction();
        await priorProducer.ProduceAsync(
            inputPartition,
            new Message<byte[], byte[]> { Key = "prior"u8.ToArray(), Value = "prior"u8.ToArray() });

        using var successorProducer = CreateProducer(servers, transactionalId);
        successorProducer.InitTransactions(TimeSpan.FromSeconds(30));
        var fencingError = Assert.Throws<KafkaException>(
            () => priorProducer.CommitTransaction(TimeSpan.FromSeconds(30)));
        Assert.Equal(ErrorCode.Local_Fenced, fencingError.Error.Code);

        successorProducer.BeginTransaction();
        await successorProducer.ProduceAsync(
            inputPartition,
            new Message<byte[], byte[]> { Key = "successor"u8.ToArray(), Value = "successor"u8.ToArray() });
        successorProducer.CommitTransaction(TimeSpan.FromSeconds(30));

        using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
        {
            BootstrapServers = servers,
            GroupId = $"fencing-reader-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            IsolationLevel = IsolationLevel.ReadCommitted,
            EnablePartitionEof = true
        })
            .SetKeyDeserializer(Deserializers.ByteArray)
            .SetValueDeserializer(Deserializers.ByteArray)
            .Build();
        consumer.Assign(new TopicPartitionOffset(inputPartition, Offset.Beginning));

        var visibleValues = new List<string>();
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
                break;
            }

            visibleValues.Add(Encoding.UTF8.GetString(result.Message.Value));
        }

        Assert.Equal(new[] { "successor" }, visibleValues);
    }

    private static IProducer<byte[], byte[]> CreateProducer(string bootstrapServers, string transactionalId) =>
        new ProducerBuilder<byte[], byte[]>(new ProducerConfig
        {
            BootstrapServers = bootstrapServers,
            TransactionalId = transactionalId,
            Acks = Acks.All
        })
            .SetKeySerializer(Serializers.ByteArray)
            .SetValueSerializer(Serializers.ByteArray)
            .Build();
}
