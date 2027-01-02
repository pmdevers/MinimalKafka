using Confluent.Kafka;
using MinimalKafka.Hosting;

namespace MinimalKafka.Tests.Hosting;

public sealed class KafkaTransactionFencingTests
{
    [Fact]
    public void TransactionalId_IsStableAndScopedToGroupAndInputPartition()
    {
        var first = KafkaTransactionFactory.CreateTransactionalId(
            "orders-app", new TopicPartition("orders", new Partition(3)));
        var samePartition = KafkaTransactionFactory.CreateTransactionalId(
            "orders-app", new TopicPartition("orders", new Partition(3)));

        Assert.Equal(first, samePartition);
        Assert.NotEqual(first, KafkaTransactionFactory.CreateTransactionalId(
            "payments-app", new TopicPartition("orders", new Partition(3))));
        Assert.NotEqual(first, KafkaTransactionFactory.CreateTransactionalId(
            "orders-app", new TopicPartition("payments", new Partition(3))));
        Assert.NotEqual(first, KafkaTransactionFactory.CreateTransactionalId(
            "orders-app", new TopicPartition("orders", new Partition(4))));
        Assert.StartsWith("MinimalKafka-", first);
        Assert.True(first.Length <= 255);
    }

    [Fact]
    public void TransactionalId_EncodesGroupAndTopicBoundariesWithoutAmbiguity()
    {
        var first = KafkaTransactionFactory.CreateTransactionalId(
            "ab", new TopicPartition("c", new Partition(0)));
        var second = KafkaTransactionFactory.CreateTransactionalId(
            "a", new TopicPartition("bc", new Partition(0)));

        Assert.NotEqual(first, second);
    }
}
