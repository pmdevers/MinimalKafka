using Microsoft.Extensions.Options;
using MinimalKafka.Stream.Aggregate;
using RocksDbSharp;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MinimalKafka.Stream.Storage.RocksDB;

internal sealed class RocksDBAggregateStore<TKey, TState>(
    RocksDBAggregateDatabase database,
    IOptions<AggregateStorageOptions> storageOptions)
    : IAggregateStore<TKey, TState>
    where TKey : notnull
{
    private readonly JsonSerializerOptions _json = storageOptions.Value.Json;
    private readonly string _prefix = "store/" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
        new[] { TypeId(typeof(TKey)), TypeId(typeof(TState)) })) + "/";

    public Task<AggregateSnapshot<TState>?> LoadAsync(TKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var value = database.Db.Get(Encoding.UTF8.GetBytes(SnapshotKey(JsonSerializer.SerializeToUtf8Bytes(key, _json))));
        if (value is null)
        {
            return Task.FromResult<AggregateSnapshot<TState>?>(null);
        }

        var saved = Deserialize<StoredSnapshot>(value);
        var offsets = saved.Offsets.ToDictionary(
            item => new AggregatePartition(item.Topic, item.Partition), item => item.Offset);
        return Task.FromResult<AggregateSnapshot<TState>?>(
            new AggregateSnapshot<TState>(Deserialize<TState>(saved.State), saved.Revision, offsets));
    }

    public Task CommitAsync(TKey key, AggregateSnapshot<TState> snapshot, long? expectedRevision,
        AggregateOutboxMessage<TKey, TState> output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        var keyBytes = JsonSerializer.SerializeToUtf8Bytes(key, _json);
        var state = JsonSerializer.SerializeToUtf8Bytes(snapshot.State, _json);
        if (snapshot.Revision != checked((expectedRevision ?? 0) + 1) ||
            output.Revision != snapshot.Revision ||
            !keyBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(output.Key, _json)) ||
            !state.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(output.State, _json)) ||
            !snapshot.Offsets.TryGetValue(output.Source, out var sourceOffset) || sourceOffset != output.Offset)
        {
            throw new ArgumentException("The snapshot and outbox message do not describe the same transition.");
        }

        var saved = new StoredSnapshot(state, snapshot.Revision, snapshot.Offsets.Select(
            item => new OffsetEntry(item.Key.Topic, item.Key.Partition, item.Value)).ToArray());
        var snapshotBytes = JsonSerializer.SerializeToUtf8Bytes(saved, _json);
        var messageBytes = JsonSerializer.SerializeToUtf8Bytes(output, _json);
        var snapshotKey = SnapshotKey(keyBytes);
        var idKey = "id/" + output.Id.ToString("N");
        var sequenceKey = _prefix + "sequence";


        lock (database.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = database.Db.Get(Encoding.UTF8.GetBytes(snapshotKey));
            var revision = current is null ? (long?)null : Deserialize<StoredSnapshot>(current).Revision;
            if (revision != expectedRevision)
            {
                throw new AggregateConcurrencyException("The aggregate was modified concurrently.");
            }
            if (database.Db.Get(idKey) is not null)
            {
                throw new InvalidOperationException("The outbox message identifier already exists.");
            }

            var sequence = checked(LastSequence() + 1);
            var pendingKey = PendingKey(sequence);
            using var batch = new WriteBatch();
            batch.Put(Encoding.UTF8.GetBytes(snapshotKey), snapshotBytes);
            batch.Put(sequenceKey, sequence.ToString(CultureInfo.InvariantCulture));
            batch.Put(Encoding.UTF8.GetBytes(pendingKey), messageBytes);
            batch.Put(idKey, pendingKey);
            database.Db.Write(batch, database.DurableWrites);
        }

        return Task.CompletedTask;
    }

    public async Task<IAsyncDisposable> AcquireDispatchLeaseAsync(CancellationToken cancellationToken)
    {
        var semaphore = database.GetDispatchLock(_prefix);
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new DispatchLease(semaphore);
    }

    public Task<AggregateOutboxMessage<TKey, TState>?> GetPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (database.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = FindPending();
            return Task.FromResult(pending is null ? null : Deserialize<AggregateOutboxMessage<TKey, TState>>(pending.Value.Value));
        }
    }

    public Task CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (database.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = FindPending();
            if (pending is null || Deserialize<AggregateOutboxMessage<TKey, TState>>(pending.Value.Value).Id != id)
            {
                throw new InvalidOperationException("The pending outbox message has changed.");
            }

            using var batch = new WriteBatch();
            batch.Delete(pending.Value.Key);
            batch.Delete(Encoding.UTF8.GetBytes("id/" + id.ToString("N")));
            database.Db.Write(batch, database.DurableWrites);
        }
        return Task.CompletedTask;
    }

    private (byte[] Key, byte[] Value)? FindPending()
    {
        var prefix = Encoding.UTF8.GetBytes(_prefix + "pending/");
        using var iterator = database.Db.NewIterator();
        iterator.Seek(database.PendingCursors.GetValueOrDefault(_prefix, prefix));
        if (iterator.Valid())
        {
            var key = iterator.Key();
            if (key.AsSpan().StartsWith(prefix))
            {
                database.PendingCursors[_prefix] = key;
                return (key, iterator.Value());
            }
        }

        // Nothing is pending, so later lookups can start after the last assigned sequence.
        database.PendingCursors[_prefix] = Encoding.UTF8.GetBytes(PendingKey(checked(LastSequence() + 1)));
        return null;
    }

    private long LastSequence()
    {
        var value = database.Db.Get(Encoding.UTF8.GetBytes(_prefix + "sequence"));
        return value is null ? 0 : long.Parse(Encoding.UTF8.GetString(value), CultureInfo.InvariantCulture);
    }

    private string PendingKey(long sequence) =>
        _prefix + "pending/" + sequence.ToString("D20", CultureInfo.InvariantCulture);

    private string SnapshotKey(byte[] key) => _prefix + "snapshot/" + Convert.ToBase64String(key);

    private TValue Deserialize<TValue>(byte[] value) =>
        JsonSerializer.Deserialize<TValue>(value, _json)
        ?? throw new InvalidOperationException($"Could not deserialize aggregate value of type '{typeof(TValue)}'.");

    private static string TypeId(Type type)
    {
        if (type.IsArray)
        {
            var suffix = type.IsSZArray ? "[]" : "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsSZArray && type.GetArrayRank() == 1)
            {
                suffix = "[*]";
            }
            return TypeId(type.GetElementType()!) + suffix;
        }
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var name = definition.Assembly.GetName().Name + ":" + definition.FullName;
        return type.IsGenericType ? name + "[" + string.Join(",", type.GetGenericArguments().Select(TypeId)) + "]" : name;
    }

    private sealed record OffsetEntry(string Topic, int Partition, long Offset);
    private sealed record StoredSnapshot(byte[] State, long Revision, OffsetEntry[] Offsets);

    private sealed class DispatchLease(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }
}
