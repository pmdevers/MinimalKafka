using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class AggregateWireContractTests
{
    [Theory]
    [InlineData(MessageFormats.Json)]
    [InlineData(MessageFormats.Avro)]
    [InlineData(MessageFormats.Protobuf)]
    public async Task ProcessAsync_UsesConfiguredSerializerAndResolvedEventType(string format)
    {
        var payload = new byte[] { 1, 2, 3 };
        var serializer = Substitute.For<IKafkaSerializer>();
        serializer.Format.Returns(format);
        serializer.DeserializeAsync(payload, typeof(TestUserCreated), "events", Arg.Any<KafkaHeaders>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<object?>(new TestUserCreated("u-1", "pat")));
        var serializers = Substitute.For<IKafkaSerializerRegistry>();
        serializers.Get(format).Returns(serializer);
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        var producer = Substitute.For<IKafkaProducer>();
        var context = CreateContext(producer, payload, format, serializers);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));
        var processor = CreateProcessor(store);

        await processor.ProcessAsync(context, "u-1", CancellationToken.None);

        await serializer.Received(1).DeserializeAsync(payload, typeof(TestUserCreated), "events", context.Headers, CancellationToken.None);
        await store.Received(1).CommitAsync("u-1", Arg.Is<AggregateSnapshot<TestUser>>(s => s.State == new TestUser("u-1", "pat")), null,
            Arg.Is<AggregateOutboxMessage<string, TestUser>>(m => m.Topic == "users" && m.Offset == 1), CancellationToken.None);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task ProcessAsync_RejectsMissingEventTypeHeader(string? header)
    {
        var producer = Substitute.For<IKafkaProducer>();
        var context = CreateContext(producer, [], MessageFormats.Json);
        if (header is not null)
        {
            context.Headers.Set(AggregateHeaders.EventTypeHeaderName, header);
        }
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        var processor = CreateProcessor(store);

        await processor.ProcessAsync(context, "u-1", CancellationToken.None);

        await producer.Received(1).ProduceAsync(
            "errors",
            "u-1",
            Arg.Is<AggregateError>(e => e.ErrorMessage.Contains(AggregateHeaders.EventTypeHeaderName)),
            null,
            null,
            CancellationToken.None);
        await store.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task ProcessAsync_AppliesEventWithSameOffsetFromDifferentPartition()
    {
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        store.LoadAsync("u-1", CancellationToken.None).Returns(Task.FromResult<AggregateSnapshot<TestUser>?>(
            new AggregateSnapshot<TestUser>(new TestUser("u-1", "pat"), 1, new Dictionary<AggregatePartition, long> { [new("events", 5)] = 1 })));
        var producer = Substitute.For<IKafkaProducer>();
        var payload = new byte[] { 1 };
        var serializer = Substitute.For<IKafkaSerializer>();
        serializer.DeserializeAsync(payload, typeof(TestUserCreated), "events", Arg.Any<KafkaHeaders>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<object?>(new TestUserCreated("u-1", "pat")));
        var serializers = Substitute.For<IKafkaSerializerRegistry>();
        serializers.Get(MessageFormats.Json).Returns(serializer);
        var context = CreateContext(producer, payload, MessageFormats.Json, serializers);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));

        await CreateProcessor(store).ProcessAsync(context, "u-1", CancellationToken.None);

        await store.Received(1).CommitAsync("u-1", Arg.Is<AggregateSnapshot<TestUser>>(s => s.Offsets.Count == 2),
            1L, Arg.Any<AggregateOutboxMessage<string, TestUser>>(), CancellationToken.None);
    }

    [Fact]
    public async Task ProcessAsync_RejectsNullDeserializedEvent()
    {
        var payload = new byte[] { 1 };
        var serializer = Substitute.For<IKafkaSerializer>();
        serializer.DeserializeAsync(payload, typeof(TestUserCreated), "events", Arg.Any<KafkaHeaders>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<object?>(null));
        var serializers = Substitute.For<IKafkaSerializerRegistry>();
        serializers.Get(MessageFormats.Json).Returns(serializer);
        var context = CreateContext(Substitute.For<IKafkaProducer>(), payload, MessageFormats.Json, serializers);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));
        var processor = CreateProcessor(Substitute.For<IAggregateStore<string, TestUser>>());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ProcessAsync(context, "u-1", CancellationToken.None));

        Assert.Contains(typeof(TestUserCreated).FullName!, exception.Message);
    }

    [Fact]
    public async Task ProcessAsync_DoesNotDeserializeAnAlreadyAppliedOffset()
    {
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        store.LoadAsync("u-1", CancellationToken.None).Returns(Task.FromResult<AggregateSnapshot<TestUser>?>(
            new AggregateSnapshot<TestUser>(new TestUser("u-1", "pat"), 1, new Dictionary<AggregatePartition, long> { [new("events", 0)] = 1 })));
        var serializers = Substitute.For<IKafkaSerializerRegistry>();
        var context = CreateContext(Substitute.For<IKafkaProducer>(), [], MessageFormats.Json, serializers);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));

        await CreateProcessor(store).ProcessAsync(context, "u-1", CancellationToken.None);

        serializers.DidNotReceive().Get(Arg.Any<string?>());
    }

    [Fact]
    public async Task ProcessAsync_PublishesErrorForUnknownEventTypeWithoutDeserializing()
    {
        var producer = Substitute.For<IKafkaProducer>();
        var serializers = Substitute.For<IKafkaSerializerRegistry>();
        var context = CreateContext(producer, [], MessageFormats.Json, serializers);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, "Unknown");
        var processor = CreateProcessor(Substitute.For<IAggregateStore<string, TestUser>>());

        await processor.ProcessAsync(context, "u-1", CancellationToken.None);

        serializers.DidNotReceive().Get(Arg.Any<string?>());
        await producer.Received(1).ProduceAsync(
            "errors", "u-1", Arg.Is<AggregateError>(error => error.EventName == "Unknown"),
            null, null, CancellationToken.None);
    }

    [Fact]
    public async Task ProcessAsync_StampsErrorsWithTimeProviderAndPartition()
    {
        var now = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection()
            .AddSingleton(Substitute.For<IKafkaSerializerRegistry>())
            .AddSingleton<TimeProvider>(new FixedTimeProvider(now))
            .BuildServiceProvider();
        var context = new KafkaContext(new ConsumeResult<byte[], byte[]>
        {
            Topic = "events",
            Partition = new Partition(3),
            Offset = new Offset(9),
            Message = new Message<byte[], byte[]> { Key = "u-1"u8.ToArray(), Value = [], Headers = [] }
        }, producer, services, CancellationToken.None) { Format = MessageFormats.Json };
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, "Unknown");

        await CreateProcessor(Substitute.For<IAggregateStore<string, TestUser>>()).ProcessAsync(context, "u-1", CancellationToken.None);

        await producer.Received(1).ProduceAsync(
            "errors", "u-1",
            Arg.Is<AggregateError>(e => e.Timestamp == now.UtcDateTime && e.Partition == 3 && e.Offset == 9),
            null, null, CancellationToken.None);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static AggregateProcessor<string, TestUser> CreateProcessor(IAggregateStore<string, TestUser> store) =>
        new(store, new TestUserProjector(), new AggregateProcessorOptions { StateTopic = "users", ErrorTopic = "errors" });

    private static KafkaContext CreateContext(IKafkaProducer producer, byte[] payload, string format, IKafkaSerializerRegistry? serializers = null) =>
        new(new ConsumeResult<byte[], byte[]>
        {
            Topic = "events",
            Partition = new Partition(0),
            Offset = new Offset(1),
            Message = new Message<byte[], byte[]> { Key = "u-1"u8.ToArray(), Value = payload, Headers = [] }
        }, producer, new ServiceCollection().AddSingleton(serializers ?? Substitute.For<IKafkaSerializerRegistry>()).BuildServiceProvider(), CancellationToken.None)
        {
            Format = format
        };
}

