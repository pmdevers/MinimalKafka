using MinimalKafka.Stream.Aggregate;
using System.Text.Json;

namespace Examples.Infrastructure.Storage;

public class InMemoryAggregateStore<TKey, T> : IAggregateStore<TKey, T>
    where TKey : notnull
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);
    private readonly Dictionary<TKey, AggregateSnapshot<T>> _store = [];
    private readonly Queue<AggregateOutboxMessage<TKey, T>> _pending = [];

    public Task<AggregateSnapshot<T>?> LoadAsync(TKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            return Task.FromResult(_store.TryGetValue(key, out var item) ? CloneSnapshot(item) : null);
        }
    }

    public Task CommitAsync(TKey key, AggregateSnapshot<T> snapshot, long? expectedRevision,
        AggregateOutboxMessage<TKey, T> output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            var actualRevision = _store.TryGetValue(key, out var current) ? current.Revision : (long?)null;
            if (actualRevision != expectedRevision)
            {
                throw new AggregateConcurrencyException($"Aggregate '{key}' was modified concurrently.");
            }

            var saved = CloneSnapshot(snapshot);
            var message = output with { Key = Clone(output.Key), State = Clone(output.State) };
            _store[key] = saved;
            _pending.Enqueue(message);
        }
        return Task.CompletedTask;
    }

    public Task<AggregateOutboxMessage<TKey, T>?> GetPendingAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            return Task.FromResult(_pending.TryPeek(out var item) ? item with { Key = Clone(item.Key), State = Clone(item.State) } : null);
        }
    }

    public async Task<IAsyncDisposable> AcquireDispatchLeaseAsync(CancellationToken cancellationToken)
    {
        await _dispatchLock.WaitAsync(cancellationToken);
        return new DispatchLease(_dispatchLock);
    }

    public Task CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (!_pending.TryPeek(out var item) || item.Id != id)
            {
                throw new InvalidOperationException("The pending outbox message has changed.");
            }
            _pending.Dequeue();
        }
        return Task.CompletedTask;
    }

    private static AggregateSnapshot<T> CloneSnapshot(AggregateSnapshot<T> snapshot) =>
        new(Clone(snapshot.State), snapshot.Revision, new Dictionary<AggregatePartition, long>(snapshot.Offsets));

    private static TValue Clone<TValue>(TValue value) =>
        JsonSerializer.Deserialize<TValue>(JsonSerializer.SerializeToUtf8Bytes(value))
        ?? throw new InvalidOperationException("The aggregate value could not be copied.");

    private sealed class DispatchLease(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
