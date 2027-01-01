using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Storage.RocksDB;

namespace MinimalKafka.RocksDB.Tests;

public class StreamStore_Tests
{
    [Fact]
    public void WithRocksDB_Should_Register_RocksdbFactory()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();

        Assert.IsType<RocksDBStreamStoreFactory>(provider.GetRequiredService<IKafkaStoreFactory>());
    }

    [Fact]
    public async Task AddOrUpdate_WithNewKey_ShouldAddValue()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        var store = provider.GetRequiredService<IKafkaStoreFactory>().GetStore("test");
        var key = "key"u8.ToArray();
        var value = "value"u8.ToArray();

        await store.AddOrUpdate(key, value);

        Assert.Equal(value, await store.FindByKeyAsync(key));
        Assert.Null(await store.FindByKeyAsync("missing"u8.ToArray()));
    }

    [Fact]
    public async Task AddOrUpdate_ReplacesValuesAndIsolatesTopics()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        var factory = provider.GetRequiredService<IKafkaStoreFactory>();
        var first = factory.GetStore("first");
        var second = factory.GetStore("second");
        var key = "key"u8.ToArray();

        await first.AddOrUpdate(key, "old"u8.ToArray());
        await second.AddOrUpdate(key, "other"u8.ToArray());
        await first.AddOrUpdate(key, "new"u8.ToArray());

        Assert.Equal("new"u8.ToArray(), await first.FindByKeyAsync(key));
        Assert.Equal("other"u8.ToArray(), await second.FindByKeyAsync(key));
    }

    [Fact]
    public async Task RemoveAsync_DeletesKey()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        var store = provider.GetRequiredService<IKafkaStoreFactory>().GetStore("test");
        var key = "key"u8.ToArray();
        await store.AddOrUpdate(key, "value"u8.ToArray());

        await store.RemoveAsync(key);

        Assert.Null(await store.FindByKeyAsync(key));
    }

    [Fact]
    public async Task GetItems_ReturnsOnlyCurrentValuesForTheTopic()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        var factory = provider.GetRequiredService<IKafkaStoreFactory>();
        var store = factory.GetStore("first");
        await store.AddOrUpdate("one"u8.ToArray(), "old"u8.ToArray());
        await store.AddOrUpdate("one"u8.ToArray(), "new"u8.ToArray());
        await store.AddOrUpdate("two"u8.ToArray(), "two"u8.ToArray());
        await factory.GetStore("second").AddOrUpdate("three"u8.ToArray(), "other"u8.ToArray());

        var items = new List<byte[]>();
        await foreach (var item in store.GetItems())
        {
            items.Add(item);
        }

        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.SequenceEqual("new"u8.ToArray()));
        Assert.Contains(items, item => item.SequenceEqual("two"u8.ToArray()));
    }

    [Fact]
    public async Task Restart_PreservesValuesInExistingTopics()
    {
        using var fixture = new StoreFixture();
        using (var provider = fixture.CreateProvider())
        {
            var factory = provider.GetRequiredService<IKafkaStoreFactory>();
            await factory.GetStore("first").AddOrUpdate("key"u8.ToArray(), "one"u8.ToArray());
            await factory.GetStore("second").AddOrUpdate("key"u8.ToArray(), "two"u8.ToArray());
        }

        using var restarted = fixture.CreateProvider();
        var reopened = restarted.GetRequiredService<IKafkaStoreFactory>();
        Assert.Equal("one"u8.ToArray(), await reopened.GetStore("first").FindByKeyAsync("key"u8.ToArray()));
        Assert.Equal("two"u8.ToArray(), await reopened.GetStore("second").FindByKeyAsync("key"u8.ToArray()));
    }

    [Fact]
    public async Task TaskStores_RestoreAndRemainIsolatedAcrossRestart()
    {
        using var fixture = new StoreFixture();
        var id = new StreamTaskId("topology", 0);
        byte[] key = [0, 255];
        using (var provider = fixture.CreateProvider())
        {
            var factory = provider.GetRequiredService<IKafkaStoreFactory>();
            var store = factory.GetStore("store", id);
            await store.AddOrUpdate(key, "old"u8.ToArray());
            await store.RestoreUpsertAsync(key, "restored"u8.ToArray());
            await store.RestoreUpsertAsync("empty"u8.ToArray(), Array.Empty<byte>());
            await factory.GetStore("store", new StreamTaskId("topology", 1)).AddOrUpdate(key, "partition"u8.ToArray());
            await factory.GetStore("store", new StreamTaskId("other", 0)).AddOrUpdate(key, "topology"u8.ToArray());
            await factory.GetStore("other", id).AddOrUpdate(key, "store"u8.ToArray());
            await factory.GetStore("store").AddOrUpdate(key, "legacy"u8.ToArray());
            Assert.Equal(id, store.TaskId);
            Assert.Equal("store", store.StoreName);
            Assert.Throws<ArgumentNullException>(() => factory.GetStore("store", default));
        }

        using var restarted = fixture.CreateProvider();
        var reopened = restarted.GetRequiredService<IKafkaStoreFactory>();
        var restored = reopened.GetStore("store", id);
        Assert.Equal("restored"u8.ToArray(), await restored.FindByKeyAsync(key));
        Assert.Empty((await restored.FindByKeyAsync("empty"u8.ToArray()))!);
        await restored.RestoreDeleteAsync(key);
        await restored.RestoreDeleteAsync(key);
        Assert.Null(await restored.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("topology", 1)).FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("other", 0)).FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await reopened.GetStore("other", id).FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await reopened.GetStore("store").FindByKeyAsync(key));
        var items = new List<byte[]>();
        await foreach (var item in restored.GetItems()) items.Add(item);
        Assert.Empty(Assert.Single(items));
    }

    [Fact]
    public async Task ClearAsync_RemovesOnlyTaskStateAndPersistsAcrossRestart()
    {
        using var fixture = new StoreFixture();
        var id = new StreamTaskId("topology", 0);
        byte[] key = [0, 255];
        using (var provider = fixture.CreateProvider())
        {
            var factory = provider.GetRequiredService<IKafkaStoreFactory>();
            var store = factory.GetStore("store", id);
            await store.AddOrUpdate(key, "stale"u8.ToArray());
            await store.AddOrUpdate(Array.Empty<byte>(), "empty-key"u8.ToArray());
            await store.AddOrUpdate("stale2"u8.ToArray(), "stale2"u8.ToArray());
            await factory.GetStore("store", new StreamTaskId("topology", 1)).AddOrUpdate(key, "partition"u8.ToArray());
            await factory.GetStore("store", new StreamTaskId("other", 0)).AddOrUpdate(key, "topology"u8.ToArray());
            await factory.GetStore("other", id).AddOrUpdate(key, "store"u8.ToArray());
            await factory.GetStore("store").AddOrUpdate(key, "legacy"u8.ToArray());
            await store.ClearAsync();
            await store.ClearAsync();
        }

        using var restarted = fixture.CreateProvider();
        var reopened = restarted.GetRequiredService<IKafkaStoreFactory>();
        var restored = reopened.GetStore("store", id);
        Assert.Null(await restored.FindByKeyAsync(key));
        Assert.Null(await restored.FindByKeyAsync(Array.Empty<byte>()));
        Assert.Null(await restored.FindByKeyAsync("stale2"u8.ToArray()));
        var items = new List<byte[]>();
        await foreach (var item in restored.GetItems()) items.Add(item);
        Assert.Empty(items);
        await restored.RestoreUpsertAsync(key, "replayed"u8.ToArray());
        Assert.Equal("replayed"u8.ToArray(), await restored.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("topology", 1)).FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("other", 0)).FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await reopened.GetStore("other", id).FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await reopened.GetStore("store").FindByKeyAsync(key));
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("MinimalKafka-RocksDB-").FullName;

        public ServiceProvider CreateProvider()
        {
            var services = new ServiceCollection();
            services.AddMinimalKafka(builder => builder.WithRocksDB(options => options.DataPath = _path));
            return services.BuildServiceProvider();
        }

        public void Dispose() => Directory.Delete(_path, true);
    }
}
