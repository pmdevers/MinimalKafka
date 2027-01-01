using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Stream;

public class TaskStoreTests
{
    [Fact]
    public void CustomTaskStoreWithoutClear_FailsRatherThanLeavingStaleState()
    {
        ITaskKafkaStore store = new CustomTaskStore();
        Assert.Throws<NotSupportedException>(() => store.ClearAsync());
    }

    [Fact]
    public async Task InMemory_TaskStoresAreIsolatedAndRestoreLocally()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IKafkaStoreFactory>();
        var id = new StreamTaskId("topology", 0);
        var store = factory.GetStore("store", id);
        var otherPartition = factory.GetStore("store", new StreamTaskId("topology", 1));
        var otherTopology = factory.GetStore("store", new StreamTaskId("topology2", 0));
        var otherStore = factory.GetStore("other", id);
        var legacy = factory.GetStore("store");
        byte[] key = [0, 255];

        await store.AddOrUpdate(key, "old"u8.ToArray());
        await otherPartition.AddOrUpdate(key, "partition"u8.ToArray());
        await otherTopology.AddOrUpdate(key, "topology"u8.ToArray());
        await otherStore.AddOrUpdate(key, "store"u8.ToArray());
        await legacy.AddOrUpdate(key, "legacy"u8.ToArray());
        await store.RestoreUpsertAsync(key, "restored"u8.ToArray());
        await store.RestoreUpsertAsync("empty"u8.ToArray(), Array.Empty<byte>());

        Assert.Equal(id, store.TaskId);
        Assert.Equal("store", store.StoreName);
        Assert.Equal("restored"u8.ToArray(), await factory.GetStore("store", id).FindByKeyAsync(key));
        Assert.Empty((await store.FindByKeyAsync("empty"u8.ToArray()))!);
        await store.RestoreDeleteAsync(key);
        await store.RestoreDeleteAsync(key);
        Assert.Null(await store.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await otherPartition.FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await otherTopology.FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await otherStore.FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await legacy.FindByKeyAsync(key));
        var items = new List<byte[]>();
        await foreach (var item in store.GetItems()) items.Add(item);
        Assert.Empty(Assert.Single(items));
        Assert.Throws<ArgumentNullException>(() => factory.GetStore("store", default));

        await store.AddOrUpdate(key, "stale"u8.ToArray());
        await store.ClearAsync();
        await store.ClearAsync();
        Assert.Null(await store.FindByKeyAsync(key));
        Assert.Null(await store.FindByKeyAsync("empty"u8.ToArray()));
        items.Clear();
        await foreach (var item in store.GetItems()) items.Add(item);
        Assert.Empty(items);
        await store.RestoreUpsertAsync(key, "replayed"u8.ToArray());
        Assert.Equal("replayed"u8.ToArray(), await store.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await otherPartition.FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await otherTopology.FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await otherStore.FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await legacy.FindByKeyAsync(key));
    }

    private sealed class CustomTaskStore : ITaskKafkaStore
    {
        public IServiceProvider ServiceProvider => throw new NotSupportedException();
        public string TopicName => "store";
        public StreamTaskId TaskId => new("topology", 0);
        public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) => throw new NotSupportedException();
        public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key) => throw new NotSupportedException();
        public ValueTask RemoveAsync(ReadOnlyMemory<byte> key) => throw new NotSupportedException();
        public IAsyncEnumerable<byte[]> GetItems() => throw new NotSupportedException();
        public ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value) => throw new NotSupportedException();
        public ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key) => throw new NotSupportedException();
    }
}
