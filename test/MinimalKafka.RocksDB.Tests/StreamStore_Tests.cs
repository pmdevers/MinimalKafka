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
