using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MinimalKafka.Hosting;
using MinimalKafka.Middleware.Resilience;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Stream;

public sealed class StreamStateRecoveryTests
{
    [Fact]
    public async Task BufferedWrites_RollBackRetryAndOnlyApplyAfterTransactionCommit()
    {
        using var fixture = new Fixture();
        await fixture.InitializeAsync();
        using var binding = fixture.Message.Bind();
        var stale = fixture.Factory.GetStore("state", fixture.Id);
        await stale.AddOrUpdate("key"u8, "failed"u8);
        Assert.Equal("original"u8.ToArray(), await fixture.Raw.FindByKeyAsync("key"u8));
        fixture.Message.Rollback();
        await Assert.ThrowsAsync<StreamStateException>(() => stale.FindByKeyAsync("key"u8).AsTask());

        var retry = fixture.Factory.GetStore("state", fixture.Id);
        Assert.Equal("original"u8.ToArray(), await retry.FindByKeyAsync("key"u8));
        await retry.RemoveAsync("key"u8.ToArray());
        await retry.AddOrUpdate("empty"u8, []);
        var records = new List<(byte[] Key, byte[]? Value)>();
        var transaction = new RecordingTransaction
        {
            Write = (partition, key, value) =>
            {
                Assert.Equal(new TopicPartition(fixture.Topic, 0), partition);
                records.Add((key, value));
                return Task.CompletedTask;
            }
        };
        await fixture.Message.FlushAsync(transaction);
        Assert.Equal("original"u8.ToArray(), await fixture.Raw.FindByKeyAsync("key"u8));
        Assert.Contains(records, record => record.Key.SequenceEqual(new byte[] { 1 }.Concat("key"u8.ToArray())) && record.Value is null);
        Assert.Contains(records, record => record.Key[0] == 0);
        await fixture.Message.CommitAsync();
        Assert.Null(await fixture.Raw.FindByKeyAsync("key"u8));
        Assert.Empty((await fixture.Raw.FindByKeyAsync("empty"u8))!);
    }

    [Fact]
    public async Task RetryAndDeadLetter_DiscardMutationsBeforeRestartingTransaction()
    {
        using var fixture = new Fixture();
        await fixture.InitializeAsync();
        using var binding = fixture.Message.Bind();
        var transaction = new RecordingTransaction();
        fixture.Context.StreamTransaction = transaction;
        var retry = new RetryMiddleware(new RetryOptions { MaxAttempts = 2, Delay = TimeSpan.Zero },
            NullLogger<RetryMiddleware>.Instance);
        var attempt = 0;
        await retry.InvokeAsync(fixture.Context, async _ =>
        {
            var store = fixture.Factory.GetStore("state", fixture.Id);
            Assert.Equal("original"u8.ToArray(), await store.FindByKeyAsync("key"u8));
            await store.AddOrUpdate("key"u8, "attempt"u8);
            if (++attempt == 1)
            {
                throw new InvalidOperationException("retry");
            }
        });
        Assert.Equal(1, transaction.Restarts);
        fixture.Message.Rollback();

        var deadLetter = new DeadLetterMiddleware("errors", NullLogger<DeadLetterMiddleware>.Instance);
        await deadLetter.InvokeAsync(fixture.Context, async _ =>
        {
            await fixture.Factory.GetStore("state", fixture.Id).RemoveAsync("key"u8.ToArray());
            throw new InvalidOperationException("poison");
        });
        Assert.Equal(2, transaction.Restarts);
        Assert.Equal("original"u8.ToArray(), await fixture.Factory.GetStore("state", fixture.Id).FindByKeyAsync("key"u8));
        await fixture.Message.FlushAsync(transaction);
        await fixture.Message.CommitAsync();
        Assert.Equal("original"u8.ToArray(), await fixture.Raw.FindByKeyAsync("key"u8));
        Assert.Equal(1, transaction.Writes);
    }

    [Fact]
    public async Task UndeclaredWrongTaskAndReleasedStoreAccess_FailClosed()
    {
        using var fixture = new Fixture();
        Assert.Throws<StreamStateException>(() => fixture.Factory.GetStore("state", fixture.Id));
        await fixture.InitializeAsync();
        using var binding = fixture.Message.Bind();
        Assert.Throws<StreamStateException>(() => fixture.Factory.GetStore("dynamic-undeclared", fixture.Id));
        Assert.Throws<StreamStateException>(() => fixture.Factory.GetStore("state", new StreamTaskId("other", 0)));
        var store = fixture.Factory.GetStore("state", fixture.Id);
        await store.AddOrUpdate("one"u8, "value"u8);
        fixture.Recovery.Release([new TopicPartition("orders", 0)]);
        await Assert.ThrowsAsync<StreamStateException>(() => store.RemoveAsync("one"u8.ToArray()).AsTask());
        await Assert.ThrowsAsync<StreamStateException>(() => fixture.Message.FlushAsync(new RecordingTransaction()));
        Assert.Null(await fixture.Raw.FindByKeyAsync("one"u8));
    }

    [Fact]
    public async Task IncompleteCheckpoint_IsNotRetriedOrDeadLettered()
    {
        using var fixture = new Fixture(offset: 5, consumer: new CommittedConsumer(5));
        var error = await Assert.ThrowsAsync<StreamStateException>(fixture.InitializeAsync);
        Assert.Contains("complete checkpoint", error.Message);
        var deadLetter = new DeadLetterMiddleware("errors", NullLogger<DeadLetterMiddleware>.Instance);
        await Assert.ThrowsAsync<StreamStateException>(() => deadLetter.InvokeAsync(fixture.Context, _ => throw error));
        var retry = new RetryMiddleware(new RetryOptions(), NullLogger<RetryMiddleware>.Instance);
        await Assert.ThrowsAsync<StreamStateException>(() => retry.InvokeAsync(fixture.Context, _ => throw error));
    }

    [Fact]
    public async Task ChangelogWriteFailure_DoesNotChangeLocalBackend()
    {
        using var fixture = new Fixture();
        await fixture.InitializeAsync();
        using var binding = fixture.Message.Bind();
        await fixture.Factory.GetStore("state", fixture.Id).AddOrUpdate("key"u8, "uncommitted"u8);
        var transaction = new RecordingTransaction { Write = (_, _, _) => throw new InvalidOperationException("broker failed") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Message.FlushAsync(transaction));
        fixture.Message.Close();
        Assert.Equal("original"u8.ToArray(), await fixture.Raw.FindByKeyAsync("key"u8));
    }

    [Fact]
    public async Task AdvancedOtherSource_RejectsIncompleteStateBeforeFirstInputOnThisSource()
    {
        using var fixture = new Fixture(consumer: new CommittedConsumer(other: 5));
        var error = await Assert.ThrowsAsync<StreamStateException>(fixture.InitializeAsync);
        Assert.Contains("other@5", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1001)]
    public async Task CheckpointAheadOfRewoundOrUnsetGroup_FailsClosed(long committed)
    {
        using var fixture = new Fixture(consumer: new CommittedConsumer(committed));
        var error = await Assert.ThrowsAsync<StreamStateException>(fixture.InitializeAsync);
        Assert.Contains("matching complete checkpoint", error.Message);
    }

    [Fact]
    public async Task PhysicalInputGap_DoesNotRequireCheckpointToEqualRecordOffset()
    {
        using var fixture = new Fixture(offset: 7);
        await fixture.InitializeAsync();
        using var binding = fixture.Message.Bind();
        Assert.Equal("original"u8.ToArray(), await fixture.Factory.GetStore("state", fixture.Id).FindByKeyAsync("key"u8));
    }

    [Fact]
    public async Task ReplayingInputBeforeUnchangedGroupCommit_FailsClosed()
    {
        using var fixture = new Fixture(offset: 0);
        var error = await Assert.ThrowsAsync<StreamStateException>(fixture.InitializeAsync);
        Assert.Contains("cannot be safely rewound", error.Message);
    }

    [Fact]
    public async Task DeadLetter_InitializesAndCheckpointsEveryTopologyConsumingTheInput()
    {
        using var fixture = new Fixture();
        var registry = new StreamTopologyRegistry();
        StreamTopologyDefinition Topology(string id, ConsumerDelegate handler) => new(id,
            [new StreamSourceNode("source", "orders", typeof(string), typeof(string))],
            new StreamOperatorNode("operator", StreamOperatorKind.Process, ["source"],
                [new StreamHandlerBinding("source", handler)], []));
        registry.Add(Topology(fixture.Id.TopologyId, _ => throw new InvalidOperationException("poison")));
        var laterInvoked = false;
        registry.Add(Topology("later", _ =>
        {
            laterInvoked = true;
            return Task.CompletedTask;
        }));
        var manager = new StreamTaskManager(registry);
        manager.Assign([new TopicPartition("orders", 0)]);
        var transaction = new RecordingTransaction();
        fixture.Context.StreamTransaction = transaction;
        var deadLetter = new DeadLetterMiddleware("errors", NullLogger<DeadLetterMiddleware>.Instance);
        await deadLetter.InvokeAsync(fixture.Context, context => manager.ProcessAsync(
            new ConsumeResult<byte[], byte[]> { Topic = "orders", Partition = 0, Message = new() }, context));
        Assert.False(laterInvoked);
        await fixture.Message.FlushAsync(transaction);
        Assert.Equal(2, transaction.Writes);
        await fixture.Message.CommitAsync();
    }

    [Fact]
    public async Task ReplayEnvelope_RestoresTombstonesAndRejectsMalformedRecords()
    {
        using var fixture = new Fixture();
        var replay = new RecoveredTaskStore(fixture.Raw, new TopicPartition(fixture.Topic, 0));
        await replay.ClearAsync();
        await replay.RestoreUpsertAsync(new byte[] { 1, 42 }, ReadOnlyMemory<byte>.Empty);
        Assert.Empty((await fixture.Raw.FindByKeyAsync(new byte[] { 42 }))!);
        await replay.RestoreDeleteAsync(new byte[] { 1, 42 });
        Assert.Null(await fixture.Raw.FindByKeyAsync(new byte[] { 42 }));
        await Assert.ThrowsAsync<StreamStateException>(() => replay.RestoreDeleteAsync(new byte[] { 0 }).AsTask());
        await Assert.ThrowsAsync<StreamStateException>(() => replay.RestoreUpsertAsync(new byte[] { 0 }, ReadOnlyMemory<byte>.Empty).AsTask());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        internal StreamTaskId Id { get; } = new("topology", 0);
        internal ITaskKafkaStore Raw { get; }
        internal RecoveringKafkaStoreFactory Factory { get; }
        internal StreamStateRecovery Recovery { get; }
        internal KafkaContext Context { get; }
        internal StreamStateMessage Message { get; }
        internal string Topic { get; }

        internal Fixture(long offset = 1, IKafkaConsumer? consumer = null)
        {
            var options = new KafkaOptions
            {
                StateRecovery = new StreamStateRecoveryOptions { Enabled = true, ApplicationId = "app", StoreNames = ["state"] }
            };
            var local = new InMemoryKafkaStoreFactory(_services);
            Raw = local.GetStore("state", Id);
            Factory = new RecoveringKafkaStoreFactory(local, Options.Create(options));
            Topic = options.StateRecovery.GetChangelogTopic(Id.TopologyId, "state");
            var topologies = new StreamTopologyRegistry();
            topologies.Add(new StreamTopologyDefinition(Id.TopologyId,
                [new StreamSourceNode("orders", "orders", typeof(string), typeof(string)),
                 new StreamSourceNode("other", "other", typeof(string), typeof(string))],
                new StreamOperatorNode("operator", StreamOperatorKind.Process, [], [], [])));
            Recovery = new StreamStateRecovery(options, Factory)
            {
                TopologyRegistry = topologies,
                RestoreStore = async (store, _, _) =>
                {
                    await store.ClearAsync();
                    await store.RestoreUpsertAsync(new byte[] { 1 }.Concat("key"u8.ToArray()).ToArray(), "original"u8.ToArray());
                    var checkpoint = new byte[sizeof(long)];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(checkpoint, 1);
                    await store.RestoreUpsertAsync(new byte[] { 0 }.Concat("orders"u8.ToArray()).ToArray(), checkpoint);
                }
            };
            Context = new KafkaContext(new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders", Partition = 0, Offset = offset,
                Message = new Message<byte[], byte[]> { Key = [], Value = [], Headers = [] }
            }, Substitute.For<IKafkaProducer>(), _services, CancellationToken.None) { StreamTaskId = Id };
            Message = Recovery.CreateMessage(Context, consumer ?? new CommittedConsumer());
            Context.StreamState = Message;
        }

        internal Task InitializeAsync() => Message.InitializeTaskAsync(Id);
        public void Dispose()
        {
            Factory.Dispose();
            _services.Dispose();
        }
    }

    private sealed class RecordingTransaction : IKafkaTransaction
    {
        public IKafkaProducer Producer { get; } = Substitute.For<IKafkaProducer>();
        internal Func<TopicPartition, byte[], byte[]?, Task>? Write { get; init; }
        internal int Restarts { get; private set; }
        internal int Writes { get; private set; }
        public void Begin() { }
        public void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result) { }
        public void Abort() { }
        public void Restart() => Restarts++;
        public void Dispose() { }
        public Task ProduceStateAsync(TopicPartition partition, byte[] key, byte[]? value, CancellationToken cancellationToken)
        {
            Writes++;
            return Write?.Invoke(partition, key, value) ?? Task.CompletedTask;
        }
    }

    private sealed class CommittedConsumer(long orders = 1, long? other = null) : IKafkaConsumer
    {
        public IReadOnlyList<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) =>
            [new TopicPartitionOffset("orders", 0, orders), new TopicPartitionOffset("other", 0, other ?? Offset.Unset.Value)];
        public void Subscribe(IEnumerable<string> topics) => throw new NotSupportedException();
        public ConsumeResult<byte[], byte[]>? Consume(TimeSpan timeout) => throw new NotSupportedException();
        public void Commit(ConsumeResult<byte[], byte[]> result) => throw new NotSupportedException();
        public void Close() { }
        public void Dispose() { }
    }
}
