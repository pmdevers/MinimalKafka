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

    public Task SaveAsync(TKey key, T state, long offset, CancellationToken cancellationToken)
    {
        _store.AddOrUpdate(key, new Aggregate<T>(state, offset), (k, v) => new Aggregate<T>(state, offset));
        return Task.CompletedTask;
    }
}
