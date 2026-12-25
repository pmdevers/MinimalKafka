using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MinimalKafka.Producing;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;
using System.Text.Json;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class AggregateProcessorTests
{
    [Fact]
    public async Task ProcessAsync_ShouldDeserializePayloadUsingEventTypeHeader()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new TestUserCreated("u-current", "current"));
        var producer = new CapturingProducer();
        var store = new CapturingStore();
        var processor = new AggregateProcessor<string, TestUser>(
            store,
            new TestUserProjector(),
            new AggregateProcessorOptions { StateTopic = "users", ErrorTopic = "errors" });
        var serializers = new MessageSerializerRegistry(
            [new JsonMessageSerializer(Options.Create(new SerializationOptions()))],
            Options.Create(new SerializationOptions()));
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "events",
                Partition = new Partition(0),
                Offset = new Offset(1),
                Message = new Message<byte[], byte[]>
                {
                    Key = "u-current"u8.ToArray(),
                    Value = payload,
                    Headers = []
                }
            },
            producer,
            new ServiceCollection().AddSingleton<IKafkaSerializerRegistry>(serializers).BuildServiceProvider(),
            CancellationToken.None)
        {
            Format = MessageFormats.Json
        };
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));

        await processor.ProcessAsync(context, "u-current", CancellationToken.None);

        Assert.Equal(new TestUser("u-current", "current"), store.SavedState);
        Assert.Equal(store.SavedState, producer.ProducedValue);
        Assert.Equal("users", producer.ProducedTopic);
    }

    private sealed class CapturingStore : IAggregateStore<string, TestUser>
    {
        public TestUser? SavedState { get; private set; }

        public Task<Aggregate<TestUser>?> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult<Aggregate<TestUser>?>(null);

        public Task SaveAsync(string key, TestUser state, long offset, int partition, long? expectedOffset, CancellationToken cancellationToken)
        {
            SavedState = state;
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingProducer : IKafkaProducer
    {
        public object? ProducedValue { get; private set; }
        public string? ProducedTopic { get; private set; }

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic,
            TKey key,
            TValue value,
            KafkaHeaders? headers = null,
            string? format = null,
            CancellationToken cancellationToken = default)
        {
            ProducedValue = value;
            ProducedTopic = topic;
            return Task.FromResult(new DeliveryResult<byte[], byte[]>());
        }
    }
}
