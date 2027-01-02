using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Stream;

public sealed class TaskStoreRestorerTests
{
    [Fact]
    public async Task Restore_ClearsStaleStateAndAppliesUpdatesTombstonesAndEmptyValues()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new InMemoryKafkaStoreFactory(services);
        var store = factory.GetStore("store", new StreamTaskId("topology", 0));
        var other = factory.GetStore("store", new StreamTaskId("topology", 1));
        await store.AddOrUpdate("stale"u8, "old"u8);
        await other.AddOrUpdate("stale"u8, "other"u8);

        await TaskStoreRestorer.RestoreAsync(store, 0, 7, Items(
            new(1, true, "key"u8.ToArray(), "first"u8.ToArray()),
            new(2, true, "key"u8.ToArray(), "second"u8.ToArray()),
            new(3, true, "key"u8.ToArray(), null),
            new(5, true, [], []),
            new(7, false, null, null)), CancellationToken.None);

        Assert.Null(await store.FindByKeyAsync("stale"u8));
        Assert.Null(await store.FindByKeyAsync("key"u8));
        Assert.Empty((await store.FindByKeyAsync([]))!);
        Assert.Equal("other"u8.ToArray(), await other.FindByKeyAsync("stale"u8));
    }

    [Fact]
    public async Task EmptyRange_ClearsStore()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new InMemoryKafkaStoreFactory(services);
        var store = factory.GetStore("store", new StreamTaskId("topology", 0));
        await store.AddOrUpdate("key"u8, "stale"u8);

        await TaskStoreRestorer.RestoreAsync(store, 4, 4, Items(), CancellationToken.None);

        Assert.Null(await store.FindByKeyAsync("key"u8));
    }

    [Fact]
    public async Task IncompleteReplay_FailsAndRetryClearsPartialState()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var factory = new InMemoryKafkaStoreFactory(services);
        var store = factory.GetStore("store", new StreamTaskId("topology", 0));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 2, Items(
                new TaskChangelogReplayItem(1, true, "partial"u8.ToArray(), "value"u8.ToArray())), CancellationToken.None));
        Assert.Contains("before the required position", error.Message);

        await TaskStoreRestorer.RestoreAsync(store, 0, 2, Items(
            new TaskChangelogReplayItem(2, true, "complete"u8.ToArray(), "value"u8.ToArray())), CancellationToken.None);
        Assert.Null(await store.FindByKeyAsync("partial"u8));
        Assert.Equal("value"u8.ToArray(), await store.FindByKeyAsync("complete"u8));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task InvalidReplay_Fails(int sequence)
    {
        var store = Substitute.For<ITaskKafkaStore>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 3, Items(InvalidSequences[sequence]), CancellationToken.None));
    }

    private static TaskChangelogReplayItem[][] InvalidSequences =>
    [
        [new TaskChangelogReplayItem(0, false, null, null)],
        [new TaskChangelogReplayItem(4, false, null, null)],
        [new TaskChangelogReplayItem(1, false, null, null), new TaskChangelogReplayItem(1, false, null, null)],
        [new TaskChangelogReplayItem(1, true, null, null)],
        [new TaskChangelogReplayItem(1, false, "key"u8.ToArray(), null)]
    ];

    [Fact]
    public async Task StoreFailure_PropagatesAndDoesNotApplyLaterRecords()
    {
        var store = Substitute.For<ITaskKafkaStore>();
        store.RestoreUpsertAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<ReadOnlyMemory<byte>>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("backend failed")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 2, Items(
                new(1, true, "key"u8.ToArray(), "value"u8.ToArray()),
                new(2, true, "later"u8.ToArray(), null)), CancellationToken.None));

        Assert.Equal("backend failed", error.Message);
        await store.DidNotReceive().RestoreDeleteAsync(Arg.Any<ReadOnlyMemory<byte>>());
    }

    [Fact]
    public async Task SourceFailure_Propagates()
    {
        var store = Substitute.For<ITaskKafkaStore>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 2, FailingItems(), CancellationToken.None));

        Assert.Equal("reader failed", error.Message);
        await store.Received(1).ClearAsync();
        await store.Received(1).RestoreUpsertAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<ReadOnlyMemory<byte>>());
    }

    [Fact]
    public async Task InvalidRangeOrPreCancelled_DoesNotClearStore()
    {
        var store = Substitute.For<ITaskKafkaStore>();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 2, 1, Items(), CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 0, Items(), cancellation.Token));

        await store.DidNotReceive().ClearAsync();
    }

    [Fact]
    public async Task Cancellation_StopsReplay()
    {
        var store = Substitute.For<ITaskKafkaStore>();
        using var cancellation = new CancellationTokenSource();
        store.RestoreUpsertAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<ReadOnlyMemory<byte>>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TaskStoreRestorer.RestoreAsync(store, 0, 2, Items(
                new(1, true, "key"u8.ToArray(), "value"u8.ToArray()),
                new(2, true, "later"u8.ToArray(), null)), cancellation.Token));
        await store.DidNotReceive().RestoreDeleteAsync(Arg.Any<ReadOnlyMemory<byte>>());
    }

    private static async IAsyncEnumerable<TaskChangelogReplayItem> Items(
        params TaskChangelogReplayItem[] items)
    {
        foreach (var item in items)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<TaskChangelogReplayItem> FailingItems()
    {
        yield return new TaskChangelogReplayItem(1, true, "key"u8.ToArray(), "value"u8.ToArray());
        await Task.Yield();
        throw new InvalidOperationException("reader failed");
    }
}
