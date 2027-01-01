using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MinimalKafka.Stream;
using System.Collections.Concurrent;

namespace MinimalKafka.PostgreSQL;

internal sealed class PostgreSqlStreamStoreFactory(
    IServiceProvider serviceProvider,
    IDbContextFactory<PostgreSqlContext> contextFactory,
    PostgreSqlInitializer initializer,
    IOptions<PostgreSqlOptions> options) : IKafkaStoreFactory
{
    private readonly ConcurrentDictionary<string, IKafkaStore> _stores = new(StringComparer.Ordinal);

    public IServiceProvider ServiceProvider { get; } = serviceProvider;

    public IKafkaStore GetStore(string topicName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        return _stores.GetOrAdd(topicName, name => new PostgreSqlStreamStore(ServiceProvider, name, contextFactory, initializer, options.Value));
    }

    public void Dispose() { }
}

internal sealed class PostgreSqlStreamStore(
    IServiceProvider serviceProvider,
    string topicName,
    IDbContextFactory<PostgreSqlContext> contextFactory,
    PostgreSqlInitializer initializer,
    PostgreSqlOptions options) : IKafkaStore
{
    public IServiceProvider ServiceProvider { get; } = serviceProvider;
    public string TopicName { get; } = topicName;

    public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) =>
        new(AddOrUpdateAsync(key.ToArray(), value.ToArray()));

    public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key) => new(FindAsync(key.ToArray()));

    public ValueTask RemoveAsync(ReadOnlyMemory<byte> key) => new(RemoveAsyncCore(key.ToArray()));

    public async IAsyncEnumerable<byte[]> GetItems()
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await foreach (var value in context.Streams.AsNoTracking().Where(x => x.StoreNamespace == options.StoreNamespace && x.Topic == TopicName)
            .Select(x => x.Value).AsAsyncEnumerable().ConfigureAwait(false))
        {
            yield return value;
        }
    }

    private async Task<byte[]> AddOrUpdateAsync(byte[] key, byte[] value)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO minimal_kafka.streams (store_namespace, topic, key, value)
            VALUES ({options.StoreNamespace}, {TopicName}, {key}, {value})
            ON CONFLICT (store_namespace, topic, key) DO UPDATE SET value = EXCLUDED.value
            """).ConfigureAwait(false);
        return value;
    }

    private async Task<byte[]?> FindAsync(byte[] key)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        return await context.Streams.AsNoTracking()
            .Where(x => x.StoreNamespace == options.StoreNamespace && x.Topic == TopicName && x.Key == key)
            .Select(x => x.Value)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private async Task RemoveAsyncCore(byte[] key)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM minimal_kafka.streams
            WHERE store_namespace = {options.StoreNamespace} AND topic = {TopicName} AND key = {key}
            """).ConfigureAwait(false);
    }
}
