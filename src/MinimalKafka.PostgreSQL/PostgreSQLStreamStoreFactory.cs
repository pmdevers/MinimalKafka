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
    private readonly ConcurrentDictionary<(string, StreamTaskId), ITaskKafkaStore> _taskStores = new();

    public IServiceProvider ServiceProvider { get; } = serviceProvider;

    public ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId.TopologyId);
        ArgumentOutOfRangeException.ThrowIfNegative(taskId.Partition);
        return _taskStores.GetOrAdd((storeName, taskId), identity =>
            new PostgreSqlTaskStreamStore(ServiceProvider, identity.Item1, identity.Item2, contextFactory, initializer, options.Value));
    }

    public void Dispose() { }
}

internal sealed class PostgreSqlTaskStreamStore(
    IServiceProvider serviceProvider,
    string storeName,
    StreamTaskId taskId,
    IDbContextFactory<PostgreSqlContext> contextFactory,
    PostgreSqlInitializer initializer,
    PostgreSqlOptions options) : ITaskKafkaStore
{
    // Encode UTF-16 code units so even names PostgreSQL text cannot represent remain distinct.
    private readonly string _storeName = Encode(storeName);
    private readonly string _topologyId = Encode(taskId.TopologyId);
    public IServiceProvider ServiceProvider { get; } = serviceProvider;
    public string StoreName { get; } = storeName;
    public StreamTaskId TaskId { get; } = taskId;

    public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) =>
        new(UpsertAsync(key.ToArray(), value.ToArray()));

    public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key) => new(FindAsync(key.ToArray()));
    public ValueTask RemoveAsync(ReadOnlyMemory<byte> key) => new(DeleteAsync(key.ToArray()));

    public async ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value) =>
        _ = await UpsertAsync(key.ToArray(), value.ToArray()).ConfigureAwait(false);

    public ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key) => new(DeleteAsync(key.ToArray()));

    public async ValueTask ClearAsync()
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM minimal_kafka.task_streams
            WHERE store_namespace = {options.StoreNamespace} AND store_name = {_storeName}
              AND topology_id = {_topologyId} AND partition = {TaskId.Partition}
            """).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<byte[]> GetItems()
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await foreach (var value in context.Database.SqlQuery<byte[]>($"""
            SELECT value AS "Value" FROM minimal_kafka.task_streams
            WHERE store_namespace = {options.StoreNamespace} AND store_name = {_storeName}
              AND topology_id = {_topologyId} AND partition = {TaskId.Partition}
            """).AsAsyncEnumerable().ConfigureAwait(false))
        {
            yield return value;
        }
    }

    private async Task<byte[]> UpsertAsync(byte[] key, byte[] value)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO minimal_kafka.task_streams (store_namespace, store_name, topology_id, partition, key, value)
            VALUES ({options.StoreNamespace}, {_storeName}, {_topologyId}, {TaskId.Partition}, {key}, {value})
            ON CONFLICT (store_namespace, store_name, topology_id, partition, key)
            DO UPDATE SET value = EXCLUDED.value
            """).ConfigureAwait(false);
        return value;
    }

    private async Task<byte[]?> FindAsync(byte[] key)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        return await context.Database.SqlQuery<byte[]>($"""
            SELECT value AS "Value" FROM minimal_kafka.task_streams
            WHERE store_namespace = {options.StoreNamespace} AND store_name = {_storeName}
              AND topology_id = {_topologyId} AND partition = {TaskId.Partition} AND key = {key}
            """).SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private async Task DeleteAsync(byte[] key)
    {
        await initializer.EnsureInitializedAsync(CancellationToken.None).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM minimal_kafka.task_streams
            WHERE store_namespace = {options.StoreNamespace} AND store_name = {_storeName}
              AND topology_id = {_topologyId} AND partition = {TaskId.Partition} AND key = {key}
            """).ConfigureAwait(false);
    }

    private static string Encode(string value) =>
        string.Concat(value.Select(c => ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture)));
}
