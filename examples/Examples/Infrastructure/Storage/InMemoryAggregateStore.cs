using MinimalKafka.Stream.Aggregate;
using System.Collections.Concurrent;

namespace Examples.Infrastructure.Storage;

public class InMemoryAggregateStore<TKey, T> : IAggregateStore<TKey, T>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Aggregate<T>> _store = new();

    public Task<Aggregate<T>?> GetAsync(TKey key, CancellationToken cancellationToken)
    {
        if (_store.TryGetValue(key, out var aggregate))
        {
            return Task.FromResult<Aggregate<T>?>(aggregate);

        }
        return Task.FromResult<Aggregate<T>?>(null);
    }

    public Task SaveAsync(TKey key, T state, long offset, int partition, long? expectedOffset, CancellationToken cancellationToken)
    {
        var next = new Aggregate<T>(state, offset, partition);
        if (expectedOffset is null)
        {
            if (!_store.TryAdd(key, next))
            {
                throw new AggregateConcurrencyException($"Aggregate '{key}' already exists.");
            }
        }
        else
        {
            var current = _store.TryGetValue(key, out var existing) ? existing : null;
            if (current is null || current.LastOffset != expectedOffset || !_store.TryUpdate(key, next, current))
            {
                throw new AggregateConcurrencyException($"Aggregate '{key}' was modified concurrently.");
            }
        }
        return Task.CompletedTask;
    }
}
