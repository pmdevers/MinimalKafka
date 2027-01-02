using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class KafkaTaskChangelogTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-changelog-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task TransactionalReplay_RestoresValuesAndTombstonesAndRejectsIncompleteSnapshot()
    {
        var servers = _kafka.GetBootstrapAddress();
        var topic = $"minimalkafka-changelog-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification
            {
                Name = topic,
                NumPartitions = 1,
                ReplicationFactor = 1,
                Configs = new Dictionary<string, string> { ["cleanup.policy"] = "compact" }
            }
        ]);
        using var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig
        {
            BootstrapServers = servers,
            TransactionalId = $"minimalkafka-changelog-{Guid.NewGuid():N}",
            Acks = Acks.All
        }).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        var options = new KafkaOptions();
        options.Common["bootstrap.servers"] = servers;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new InMemoryKafkaStoreFactory(services);
        var store = factory.GetStore("store", new StreamTaskId("named", 0));
        await store.AddOrUpdate("stale"u8, "old"u8);

        producer.BeginTransaction();
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "deleted"u8.ToArray(), "old"u8.ToArray(), CancellationToken.None);
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "deleted"u8.ToArray(), null, CancellationToken.None);
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "empty"u8.ToArray(), [], CancellationToken.None);
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "live"u8.ToArray(), "committed"u8.ToArray(), CancellationToken.None);
        producer.CommitTransaction();

        producer.BeginTransaction();
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "live"u8.ToArray(), "aborted"u8.ToArray(), CancellationToken.None);
        producer.AbortTransaction();

        await KafkaTaskChangelog.RestoreAsync(options, store, partition, TimeSpan.FromSeconds(15), CancellationToken.None);
        Assert.Null(await store.FindByKeyAsync("stale"u8));
        Assert.Null(await store.FindByKeyAsync("deleted"u8));
        Assert.Empty((await store.FindByKeyAsync("empty"u8))!);
        Assert.Equal("committed"u8.ToArray(), await store.FindByKeyAsync("live"u8));

        producer.BeginTransaction();
        try
        {
            await KafkaTaskChangelog.ProduceAsync(producer, partition, "pending"u8.ToArray(), "value"u8.ToArray(), CancellationToken.None);
            await Assert.ThrowsAsync<TimeoutException>(() => KafkaTaskChangelog.RestoreAsync(
                options, store, partition, TimeSpan.FromSeconds(2), CancellationToken.None));
        }
        finally
        {
            producer.AbortTransaction();
        }

        await KafkaTaskChangelog.RestoreAsync(options, store, partition, TimeSpan.FromSeconds(15), CancellationToken.None);
        Assert.Null(await store.FindByKeyAsync("pending"u8));
        Assert.Equal("committed"u8.ToArray(), await store.FindByKeyAsync("live"u8));
    }

    [KafkaIntegrationFact]
    public async Task TruncatedChangelog_FailsWithoutClearingStore()
    {
        var servers = _kafka.GetBootstrapAddress();
        var partition = new TopicPartition($"minimalkafka-changelog-{Guid.NewGuid():N}", 0);
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = servers }).Build();
        await admin.CreateTopicsAsync(
        [
            new TopicSpecification
            {
                Name = partition.Topic,
                NumPartitions = 1,
                ReplicationFactor = 1
            }
        ]);
        using var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig
        {
            BootstrapServers = servers,
            Acks = Acks.All
        }).Build();
        await KafkaTaskChangelog.ProduceAsync(producer, partition, "key"u8.ToArray(), "value"u8.ToArray(), CancellationToken.None);
        await admin.DeleteRecordsAsync([new TopicPartitionOffset(partition, new Offset(1))]);

        var options = new KafkaOptions();
        options.Common["bootstrap.servers"] = servers;
        options.Consumer["auto.offset.reset"] = "latest";
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new InMemoryKafkaStoreFactory(services);
        var store = factory.GetStore("store", new StreamTaskId("named", 0));
        await store.AddOrUpdate("existing"u8, "unchanged"u8);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KafkaTaskChangelog.RestoreAsync(options, store, partition, TimeSpan.FromSeconds(15), CancellationToken.None));

        Assert.Contains("complete replay cannot be guaranteed", error.Message);
        Assert.Equal("unchanged"u8.ToArray(), await store.FindByKeyAsync("existing"u8));
    }
}
