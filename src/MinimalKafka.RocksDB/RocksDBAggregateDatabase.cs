using Microsoft.Extensions.Options;
using RocksDbSharp;
using System.Collections.Concurrent;

namespace MinimalKafka.Stream.Storage.RocksDB;

internal sealed class RocksDBAggregateDatabase : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _dispatchLocks = new(StringComparer.Ordinal);

    public RocksDBAggregateDatabase(IOptions<RocksDBOptions> options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Value.DataPath);
        var path = Path.Combine(options.Value.DataPath, ".minimal-kafka-aggregates");
        Directory.CreateDirectory(path);
        Db = RocksDb.Open(new DbOptions().SetCreateIfMissing(true), path);
    }

    public RocksDb Db { get; }
    // RocksDB's exclusive database lock limits writers to this process.
    public object SyncRoot { get; } = new();
    public WriteOptions DurableWrites { get; } = new WriteOptions().SetSync(true);
    // Where each store's next pending lookup starts, to skip deleted keys. Guarded by SyncRoot.
    public Dictionary<string, byte[]> PendingCursors { get; } = new(StringComparer.Ordinal);

    public SemaphoreSlim GetDispatchLock(string storeId) =>
        _dispatchLocks.GetOrAdd(storeId, static _ => new SemaphoreSlim(1, 1));

    public void Dispose()
    {
        Db.Dispose();
        foreach (var semaphore in _dispatchLocks.Values)
        {
            semaphore.Dispose();
        }
    }
}
