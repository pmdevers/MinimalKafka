using System.Collections.Concurrent;

namespace MinimalKafka.Stream;

internal sealed class InMemoryKafkaStoreFactory(IServiceProvider serviceProvider) : IKafkaStoreFactory
{
    private readonly ConcurrentDictionary<string, InMemoryKafkaStore> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string, StreamTaskId), TaskStore> _taskStores = new();

    public IServiceProvider ServiceProvider { get; } = serviceProvider;

    public IKafkaStore GetStore(string topicName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);
        return _stores.GetOrAdd(topicName, name => new InMemoryKafkaStore(ServiceProvider, name));
    }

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

    private class InMemoryKafkaStore(IServiceProvider serviceProvider, string topicName) : IKafkaStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _items = new(StringComparer.Ordinal);

        public IServiceProvider ServiceProvider { get; } = serviceProvider;

        public string TopicName { get; } = topicName;

        protected void ClearItems() => _items.Clear();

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
    }

    private sealed class TaskStore(IServiceProvider serviceProvider, string storeName, StreamTaskId taskId)
        : InMemoryKafkaStore(serviceProvider, storeName), ITaskKafkaStore
    {
        public StreamTaskId TaskId { get; } = taskId;

        public ValueTask ClearAsync()
        {
            ClearItems();
            return ValueTask.CompletedTask;
        }

        public async ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value) =>
            _ = await AddOrUpdate(key.Span, value.Span).ConfigureAwait(false);

        public ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key) => RemoveAsync(key);
    }
}
