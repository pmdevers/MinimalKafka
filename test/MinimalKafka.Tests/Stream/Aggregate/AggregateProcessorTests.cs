using Confluent.Kafka;
using Examples.Domain;
using Examples.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MinimalKafka.Middleware.Resilience;
using MinimalKafka.Producing;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;
using System.Text.Json;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class AggregateProcessorTests
{
    [Fact]
    public async Task ProcessAsync_SkipsReplayAfterAnotherPartitionWasApplied()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(
            store, new IncrementProjector(), new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });

        await processor.ProcessAsync(CreateContext(producer, 0, 5), "key", CancellationToken.None);
        await processor.ProcessAsync(CreateContext(producer, 1, 5), "key", CancellationToken.None);
        await processor.ProcessAsync(CreateContext(producer, 0, 5), "key", CancellationToken.None);

        var snapshot = await store.LoadAsync("key", CancellationToken.None);
        Assert.Equal(2, snapshot!.State);
        Assert.Equal(2, snapshot.Revision);
        Assert.Equal(2, snapshot.Offsets.Count);
    }

    [Fact]
    public async Task ProcessAsync_ReloadsAfterRevisionConflictBeforeEnqueueing()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.LoadAsync("key", CancellationToken.None).Returns(
            Task.FromResult<AggregateSnapshot<int>?>(null),
            Task.FromResult<AggregateSnapshot<int>?>(new AggregateSnapshot<int>(10, 1, new Dictionary<AggregatePartition, long> { [new("events", 1)] = 5 })));
        var attempts = 0;
        store.When(x => x.CommitAsync(Arg.Any<string>(), Arg.Any<AggregateSnapshot<int>>(), Arg.Any<long?>(),
            Arg.Any<AggregateOutboxMessage<string, int>>(), Arg.Any<CancellationToken>()))
            .Do(_ =>
            {
                if (attempts++ == 0)
                {
                    throw new AggregateConcurrencyException("conflict");
                }
            });
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(
            store, new IncrementProjector(), new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });

        await processor.ProcessAsync(CreateContext(producer, 0, 5), "key", CancellationToken.None);

        await store.Received(1).CommitAsync("key", Arg.Is<AggregateSnapshot<int>>(s => s.State == 11 && s.Revision == 2),
            1, Arg.Is<AggregateOutboxMessage<string, int>>(m => m.State == 11), CancellationToken.None);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync<string, int>(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task ProcessAsync_ExhaustedConflictsCannotBeSwallowedByDeadLetter()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.When(x => x.CommitAsync(Arg.Any<string>(), Arg.Any<AggregateSnapshot<int>>(), Arg.Any<long?>(),
            Arg.Any<AggregateOutboxMessage<string, int>>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new AggregateConcurrencyException("conflict"));
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(
            store, new IncrementProjector(), new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        var middleware = new DeadLetterMiddleware("dlq", NullLogger<DeadLetterMiddleware>.Instance);
        var context = CreateContext(producer, 0, 5);

        await Assert.ThrowsAsync<AggregateConcurrencyException>(() =>
            middleware.InvokeAsync(context, c => processor.ProcessAsync(c, "key", CancellationToken.None)));

        await store.Received(3).LoadAsync("key", CancellationToken.None);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync<string, int>(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task ProcessAsync_RejectsSnapshotWithoutSourceCheckpoints()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.LoadAsync("key", CancellationToken.None).Returns(Task.FromResult<AggregateSnapshot<int>?>(
            new AggregateSnapshot<int>(10, 1, new Dictionary<AggregatePartition, long>())));
        var processor = new AggregateProcessor<string, int>(store, new IncrementProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        var context = CreateContext(Substitute.For<IKafkaProducer>(), 0, 5);

        await Assert.ThrowsAsync<AggregateStorageException>(() => processor.ProcessAsync(context, "key", CancellationToken.None));
        await store.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task ProcessAsync_ConcurrentPartitionsCommitBothTransitionsInRevisionOrder()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(store, new CoordinatedProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });

        await Task.WhenAll(
            processor.ProcessAsync(CreateContext(producer, 0, 5), "key", CancellationToken.None),
            processor.ProcessAsync(CreateContext(producer, 1, 5), "key", CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = await store.LoadAsync("key", CancellationToken.None);
        Assert.Equal(2, snapshot!.State);
        Assert.Equal(2, snapshot.Offsets.Count);
        var first = await store.GetPendingAsync(CancellationToken.None);
        Assert.Equal(1, first!.Revision);
        Assert.Equal(1, first.State);
        await store.CompleteAsync(first.Id, CancellationToken.None);
        var second = await store.GetPendingAsync(CancellationToken.None);
        Assert.Equal(2, second!.Revision);
        Assert.Equal(2, second.State);
    }

    [Fact]
    public void AggregateError_KeepsFiveValueConstructionAndDeconstruction()
    {
        var timestamp = DateTime.UnixEpoch;
        var error = new AggregateError("key", "event", "message", 5, timestamp);

        var (key, eventName, message, offset, time) = error;
        var restored = JsonSerializer.Deserialize<AggregateError>(JsonSerializer.Serialize(error with { Partition = 2 }));

        Assert.Equal(("key", "event", "message", 5L, timestamp), (key, eventName, message, offset, time));
        Assert.Equal(0, error.Partition);
        Assert.Equal(error with { Partition = 2 }, restored);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    public async Task InMemoryStore_RejectsTransitionsWithoutTheNextRevision(long snapshotRevision, long outputRevision)
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        var offsets = new Dictionary<AggregatePartition, long> { [source] = 5 };
        var first = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "state", "key", 1, 1, null, source, 5);
        await store.CommitAsync("key", new AggregateSnapshot<int>(1, 1, offsets), null, first, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => store.CommitAsync("key",
            new AggregateSnapshot<int>(2, snapshotRevision, offsets), 1,
            first with { Id = Guid.NewGuid(), Revision = outputRevision }, CancellationToken.None));

        Assert.Equal(1, (await store.LoadAsync("key", CancellationToken.None))!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_StoreTimeoutBypassesDeadLetter(bool failOnCommit)
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        if (failOnCommit)
        {
            store.CommitAsync(default!, default!, default, default!, default)
                .ReturnsForAnyArgs(Task.FromException(new TaskCanceledException("store timeout")));
        }
        else
        {
            store.LoadAsync("key", CancellationToken.None)
                .Returns(Task.FromException<AggregateSnapshot<int>?>(new TaskCanceledException("store timeout")));
        }
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(store, new IncrementProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        var middleware = new DeadLetterMiddleware("dlq", NullLogger<DeadLetterMiddleware>.Instance);

        var exception = await Assert.ThrowsAsync<AggregateStorageException>(() =>
            middleware.InvokeAsync(CreateContext(producer, 0, 5), c => processor.ProcessAsync(c, "key", CancellationToken.None)));

        Assert.IsType<TaskCanceledException>(exception.InnerException);
    }

    [Fact]
    public async Task ProcessAsync_StorageFailureBypassesDeadLetter()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.LoadAsync("key", CancellationToken.None).Returns(Task.FromException<AggregateSnapshot<int>?>(new IOException("store unavailable")));
        var producer = Substitute.For<IKafkaProducer>();
        var processor = new AggregateProcessor<string, int>(store, new IncrementProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        var middleware = new DeadLetterMiddleware("dlq", NullLogger<DeadLetterMiddleware>.Instance);

        var exception = await Assert.ThrowsAsync<AggregateStorageException>(() =>
            middleware.InvokeAsync(CreateContext(producer, 0, 5), c => processor.ProcessAsync(c, "key", CancellationToken.None)));
        Assert.IsType<IOException>(exception.InnerException);
    }

    [Fact]
    public async Task InMemoryStore_IsolatesMutableSnapshotsAndRejectsStaleRevision()
    {
        var store = new InMemoryAggregateStore<string, User>();
        var source = new AggregatePartition("events", 0);
        var initial = new User { Id = Guid.NewGuid(), Email = "key", Name = "original" };
        var snapshot = new AggregateSnapshot<User>(initial, 1, new Dictionary<AggregatePartition, long> { [source] = 5 });
        var output = new AggregateOutboxMessage<string, User>(Guid.NewGuid(), "state", "key", initial, 1, null, source, 5);
        await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);

        var loaded = await store.LoadAsync("key", CancellationToken.None);
        loaded!.State.Name = "changed";
        Assert.Equal("original", (await store.LoadAsync("key", CancellationToken.None))!.State.Name);
        Assert.Equal("original", (await store.GetPendingAsync(CancellationToken.None))!.State.Name);

        var second = new AggregateSnapshot<User>(loaded.State, 2, new Dictionary<AggregatePartition, long> { [new("events", 1)] = 5 });
        await store.CommitAsync("key", second, 1, output with { Id = Guid.NewGuid(), Revision = 2 }, CancellationToken.None);
        await Assert.ThrowsAsync<AggregateConcurrencyException>(() =>
            store.CommitAsync("key", snapshot, 1, output, CancellationToken.None));
    }

    [Fact]
    public async Task Dispatcher_RetriesPendingOutputWithStableIdAndCorrelation()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "state", "key", 1, 1, "trace", source, 5);
        await store.CommitAsync("key", new AggregateSnapshot<int>(1, 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        producer.ProduceAsync("state", "key", 1, Arg.Any<KafkaHeaders>(), null, CancellationToken.None)
            .Returns(_ => throw new InvalidOperationException("broker unavailable"),
                _ => Task.FromResult(new DeliveryResult<byte[], byte[]>()));
        using var provider = new ServiceCollection()
            .AddSingleton<IAggregateStore<string, int>>(store)
            .BuildServiceProvider();
        var dispatcher = new AggregateOutboxDispatcher<string, int>(
            provider.GetRequiredService<IServiceScopeFactory>(), producer, NullLogger<AggregateOutboxDispatcher<string, int>>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.Equal(message.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        Assert.True(await dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
        await producer.Received(2).ProduceAsync("state", "key", 1,
            Arg.Is<KafkaHeaders>(h => h.Get("x-aggregate-outbox-id") == message.Id.ToString("D") &&
                h.Get("x-aggregate-revision") == "1" && h.Get("x-correlation-id") == "trace"),
            null, CancellationToken.None);
    }

    [Fact]
    public async Task Dispatcher_SerializesConcurrentDispatchers()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        for (var revision = 1; revision <= 2; revision++)
        {
            var message = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "state", "key", revision, revision, null, source, revision);
            await store.CommitAsync("key",
                new AggregateSnapshot<int>(revision, revision, new Dictionary<AggregatePartition, long> { [source] = revision }),
                revision == 1 ? null : revision - 1, message, CancellationToken.None);
        }

        var producer = Substitute.For<IKafkaProducer>();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPublish = new TaskCompletionSource<DeliveryResult<byte[], byte[]>>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", 1, Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(_ => { started.TrySetResult(true); return firstPublish.Task; });
        producer.ProduceAsync("state", "key", 2, Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DeliveryResult<byte[], byte[]>()));
        using var provider = new ServiceCollection().AddSingleton<IAggregateStore<string, int>>(store).BuildServiceProvider();
        var dispatcher = new AggregateOutboxDispatcher<string, int>(
            provider.GetRequiredService<IServiceScopeFactory>(), producer, NullLogger<AggregateOutboxDispatcher<string, int>>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var first = dispatcher.DispatchOnceAsync(timeout.Token);
        await started.Task.WaitAsync(timeout.Token);
        var second = dispatcher.DispatchOnceAsync(timeout.Token);
        Assert.False(second.IsCompleted);
        firstPublish.SetResult(new DeliveryResult<byte[], byte[]>());
        Assert.True(await first);
        Assert.True(await second);
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
        await producer.Received(1).ProduceAsync("state", "key", 1, Arg.Any<KafkaHeaders>(), null, timeout.Token);
        await producer.Received(1).ProduceAsync("state", "key", 2, Arg.Any<KafkaHeaders>(), null, timeout.Token);
    }

    [Fact]
    public async Task Dispatcher_RetriesSameIdWhenAcknowledgementFails()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        var message = new AggregateOutboxMessage<string, int>(
            Guid.NewGuid(), "state", "key", 1, 1, "trace", new AggregatePartition("events", 0), 5);
        store.GetPendingAsync(CancellationToken.None).Returns(Task.FromResult<AggregateOutboxMessage<string, int>?>(message));
        store.AcquireDispatchLeaseAsync(CancellationToken.None).Returns(Task.FromResult(Substitute.For<IAsyncDisposable>()));
        var completions = 0;
        store.When(x => x.CompleteAsync(message.Id, CancellationToken.None)).Do(_ =>
        {
            if (completions++ == 0)
            {
                throw new IOException("acknowledgement failed");
            }
        });
        var producer = Substitute.For<IKafkaProducer>();
        producer.ProduceAsync("state", "key", 1, Arg.Any<KafkaHeaders>(), null, CancellationToken.None)
            .Returns(Task.FromResult(new DeliveryResult<byte[], byte[]>()));
        using var provider = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var dispatcher = new AggregateOutboxDispatcher<string, int>(
            provider.GetRequiredService<IServiceScopeFactory>(), producer, NullLogger<AggregateOutboxDispatcher<string, int>>.Instance);

        await Assert.ThrowsAsync<IOException>(() => dispatcher.DispatchOnceAsync(CancellationToken.None));
        Assert.True(await dispatcher.DispatchOnceAsync(CancellationToken.None));
        await producer.Received(2).ProduceAsync("state", "key", 1,
            Arg.Is<KafkaHeaders>(h => h.Get("x-aggregate-outbox-id") == message.Id.ToString("D")),
            null, CancellationToken.None);
    }

    private static KafkaContext CreateContext(IKafkaProducer producer, int partition, long offset)
    {
        var context = new KafkaContext(new ConsumeResult<byte[], byte[]>
        {
            Topic = "events",
            Partition = new Partition(partition),
            Offset = new Offset(offset),
            Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = [], Headers = [] }
        }, producer, new ServiceCollection().BuildServiceProvider(), CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, "increment");
        return context;
    }

    private sealed class IncrementProjector : IAggregateProjector<string, int>
    {
        public Task<ApplyResults<int>> ApplyAsync(KafkaContext context, string key, int current, CancellationToken cancellationToken) =>
            Task.FromResult(ApplyResults<int>.Ok(current + 1));
    }

    private sealed class CoordinatedProjector : IAggregateProjector<string, int>
    {
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public async Task<ApplyResults<int>> ApplyAsync(KafkaContext context, string key, int current, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                _ready.TrySetResult(true);
            }
            await _ready.Task.WaitAsync(cancellationToken);
            return ApplyResults<int>.Ok(current + 1);
        }
    }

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
        Assert.Equal(store.SavedState, store.Output?.State);
        Assert.Equal("users", store.Output?.Topic);
        Assert.Null(producer.ProducedValue);
    }

    private sealed class CapturingStore : IAggregateStore<string, TestUser>
    {
        public TestUser? SavedState { get; private set; }
        public AggregateOutboxMessage<string, TestUser>? Output { get; private set; }

        public Task<AggregateSnapshot<TestUser>?> LoadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult<AggregateSnapshot<TestUser>?>(null);

        public Task CommitAsync(string key, AggregateSnapshot<TestUser> snapshot, long? expectedRevision,
            AggregateOutboxMessage<string, TestUser> output, CancellationToken cancellationToken)
        {
            SavedState = snapshot.State;
            Output = output;
            return Task.CompletedTask;
        }

        public Task<AggregateOutboxMessage<string, TestUser>?> GetPendingAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Output);

        public Task<IAsyncDisposable> AcquireDispatchLeaseAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CompleteAsync(Guid id, CancellationToken cancellationToken) => Task.CompletedTask;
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
