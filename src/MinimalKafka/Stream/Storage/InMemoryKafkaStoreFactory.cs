using System.Collections.Concurrent;

namespace MinimalKafka.Stream;

internal sealed class InMemoryKafkaStoreFactory(IServiceProvider serviceProvider) : IKafkaStoreFactory
{
    private readonly ConcurrentDictionary<(string, StreamTaskId), TaskStore> _taskStores = new();

    public IServiceProvider ServiceProvider { get; } = serviceProvider;

    public ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId.TopologyId);
        ArgumentOutOfRangeException.ThrowIfNegative(taskId.Partition);
        return _taskStores.GetOrAdd((storeName, taskId), identity =>
            new TaskStore(ServiceProvider, identity.Item1, identity.Item2));
    }

    public void Dispose()
    {
    }

    private sealed class TaskStore(IServiceProvider serviceProvider, string storeName, StreamTaskId taskId) : ITaskKafkaStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _items = new(StringComparer.Ordinal);

        public IServiceProvider ServiceProvider { get; } = serviceProvider;

        public string StoreName { get; } = storeName;

        public StreamTaskId TaskId { get; } = taskId;

        public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            var serializedKey = Convert.ToBase64String(key);
            var serializedValue = value.ToArray();
            _items[serializedKey] = serializedValue;
            return ValueTask.FromResult(serializedValue);
        }

        public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key)
        {
            var serializedKey = Convert.ToBase64String(key);
            return ValueTask.FromResult(_items.TryGetValue(serializedKey, out var value) ? value : null);
        }

        public ValueTask RemoveAsync(ReadOnlyMemory<byte> key)
        {
            _items.TryRemove(Convert.ToBase64String(key.Span), out _);
            return ValueTask.CompletedTask;
        }

#pragma warning disable CS1998
        public async IAsyncEnumerable<byte[]> GetItems()
        {
            foreach (var item in _items.Values)
            {
                yield return item;
            }
        }
#pragma warning restore CS1998
        public ValueTask ClearAsync()
        {
            _items.Clear();
            return ValueTask.CompletedTask;
        }

        public async ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value) =>
            _ = await AddOrUpdate(key.Span, value.Span).ConfigureAwait(false);

        public ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key) => RemoveAsync(key);
    }
}
