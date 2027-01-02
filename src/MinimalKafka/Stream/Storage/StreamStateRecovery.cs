using System.Buffers.Binary;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using MinimalKafka.Hosting;

namespace MinimalKafka.Stream;

internal sealed class StreamStateRecovery(
    KafkaOptions options,
    RecoveringKafkaStoreFactory factory)
{
    private readonly Dictionary<StreamTaskId, Dictionary<string, RecoveredTaskStore>> _tasks = [];
    internal Func<ITaskKafkaStore, TopicPartition, CancellationToken, Task>? RestoreStore { get; init; }
    internal StreamTopologyRegistry? TopologyRegistry { get; init; }

    internal async Task<IReadOnlyDictionary<string, RecoveredTaskStore>> RestoreAsync(
        StreamTaskId id, CancellationToken cancellationToken)
    {
        if (_tasks.TryGetValue(id, out var existing))
        {
            return existing;
        }

        var stores = new Dictionary<string, RecoveredTaskStore>(StringComparer.Ordinal);
        foreach (var name in options.StateRecovery.StoreNames)
        {
            var store = new RecoveredTaskStore(
                factory.Local.GetStore(name, id),
                new TopicPartition(options.StateRecovery.GetChangelogTopic(id.TopologyId, name), id.Partition));
            if (RestoreStore is { } restore)
            {
                await restore(store, store.Changelog, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var admin = new AdminClientBuilder(options.CreateAdminConfig()).Build();
                var configs = await admin.DescribeConfigsAsync(
                    [new ConfigResource { Type = ResourceType.Topic, Name = store.Changelog.Topic }],
                    new DescribeConfigsOptions { RequestTimeout = options.StateRecovery.RestoreTimeout }).ConfigureAwait(false);
                var cleanup = configs.Single().Entries["cleanup.policy"].Value;
                if (cleanup != "compact")
                {
                    throw new StreamStateException($"Changelog '{store.Changelog.Topic}' requires cleanup.policy=compact (without delete).");
                }
                await KafkaTaskChangelog.RestoreAsync(
                    options, store, store.Changelog, options.StateRecovery.RestoreTimeout, cancellationToken).ConfigureAwait(false);
            }
            stores.Add(name, store);
        }

        _tasks.Add(id, stores);
        return stores;
    }

    internal StreamStateMessage CreateMessage(KafkaContext context, IKafkaConsumer? consumer = null) => new(this, factory, context, consumer);

    internal IReadOnlyDictionary<string, long?> RequiredOffsets(StreamTaskId id, KafkaContext context, IKafkaConsumer? consumer)
    {
        var required = new Dictionary<string, long?>(StringComparer.Ordinal) { [context.Topic] = null };
        if (consumer is not null && TopologyRegistry is not null)
        {
            var partitions = TopologyRegistry.Topologies.Where(topology => topology.Id == id.TopologyId)
                .SelectMany(topology => topology.Sources)
                .Select(source => new TopicPartition(source.Topic, id.Partition)).Distinct().ToArray();
            foreach (var partition in partitions)
            {
                required[partition.Topic] = null;
            }
            foreach (var committed in consumer.Committed(partitions, options.StateRecovery.RestoreTimeout))
            {
                if (committed.Offset != Offset.Unset && committed.Offset.Value < 0)
                {
                    throw new StreamStateException("Kafka returned an invalid committed group offset.");
                }
                required[committed.Topic] = committed.Offset == Offset.Unset ? null : committed.Offset.Value;
            }
        }
        return required;
    }

    internal void Release(IEnumerable<TopicPartition> partitions)
    {
        var numbers = partitions.Select(partition => partition.Partition.Value).ToHashSet();
        foreach (var id in _tasks.Keys.Where(id => numbers.Contains(id.Partition)).ToArray())
        {
            foreach (var store in _tasks[id].Values)
            {
                store.Active = false;
            }
            _tasks.Remove(id);
        }
    }

    internal void Close()
    {
        foreach (var store in _tasks.Values.SelectMany(stores => stores.Values))
        {
            store.Active = false;
        }
        _tasks.Clear();
    }
}

internal sealed class StreamStateMessage(
    StreamStateRecovery recovery,
    RecoveringKafkaStoreFactory factory,
    KafkaContext context,
    IKafkaConsumer? consumer = null)
{
    private readonly Dictionary<StreamTaskId, Dictionary<string, BufferedTaskStore>> _stores = [];
    private bool _active = true;
    private int _attempt;

    internal async Task InitializeTaskAsync(StreamTaskId id)
    {
        if (_stores.ContainsKey(id))
        {
            return;
        }

        IReadOnlyDictionary<string, RecoveredTaskStore> restored;
        IReadOnlyDictionary<string, long?> required;
        try
        {
            required = recovery.RequiredOffsets(id, context, consumer);
            restored = await recovery.RestoreAsync(id, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!context.CancellationToken.IsCancellationRequested)
        {
            throw new StreamStateException($"Could not restore task '{id}'.", exception);
        }
        foreach (var store in restored.Values)
        {
            if (store.Items.Count > 0 && store.Checkpoints.Count == 0)
            {
                throw new StreamStateException($"Changelog '{store.Changelog}' contains state without source checkpoints.");
            }
            foreach (var (topic, expectedOffset) in required)
            {
                var hasCheckpoint = store.Checkpoints.TryGetValue(topic, out var offset);
                var mismatch = hasCheckpoint;
                if (expectedOffset is { } expected)
                {
                    mismatch = hasCheckpoint ? offset != expected : expected > 0;
                }
                if (mismatch)
                {
                    throw new StreamStateException(
                        $"Changelog '{store.Changelog}' has no matching complete checkpoint for {topic}@{expectedOffset?.ToString() ?? "unset"}.");
                }
            }
        }
        if (required.GetValueOrDefault(context.Topic) is { } committedOffset && context.Offset < committedOffset)
        {
            throw new StreamStateException("Input position precedes its committed group offset; state cannot be safely rewound.");
        }
        _stores.Add(id, restored.ToDictionary(pair => pair.Key,
            pair => new BufferedTaskStore(pair.Value, this, _attempt), StringComparer.Ordinal));
    }

    internal IDisposable Bind() => factory.Bind(this);

    internal ITaskKafkaStore GetStore(string name, StreamTaskId id)
    {
        if (!_active || context.StreamTaskId != id || !_stores.TryGetValue(id, out var stores))
        {
            throw new StreamStateException($"State access requires ownership of task '{id}'.");
        }
        return stores.TryGetValue(name, out var store)
            ? store
            : throw new StreamStateException($"State store '{name}' is not declared for recovery.");
    }

    internal void CheckActive(RecoveredTaskStore store, int attempt)
    {
        if (!_active || !store.Active || attempt != _attempt || context.StreamTaskId != store.TaskId)
        {
            throw new StreamStateException("A state store handle cannot be used outside its owning task attempt.");
        }
    }

    internal void Rollback()
    {
        _attempt++;
        foreach (var (id, stores) in _stores.ToArray())
        {
            _stores[id] = stores.ToDictionary(pair => pair.Key,
                pair => new BufferedTaskStore(pair.Value.Local, this, _attempt), StringComparer.Ordinal);
        }
    }

    internal async Task FlushAsync(IKafkaTransaction transaction)
    {
        _active = false;
        foreach (var store in _stores.Values.SelectMany(stores => stores.Values))
        {
            if (!store.Local.Active)
            {
                throw new StreamStateException("Task ownership was lost before state commit.");
            }
            foreach (var (key, value) in store.Changes)
            {
                var rawKey = Convert.FromBase64String(key);
                var encodedKey = new byte[rawKey.Length + 1];
                encodedKey[0] = 1;
                rawKey.CopyTo(encodedKey, 1);
                await transaction.ProduceStateAsync(store.Local.Changelog, encodedKey, value,
                    context.CancellationToken).ConfigureAwait(false);
            }
            var checkpoint = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(checkpoint, checked(context.Offset + 1));
            var checkpointKey = new byte[Encoding.UTF8.GetByteCount(context.Topic) + 1];
            Encoding.UTF8.GetBytes(context.Topic, checkpointKey.AsSpan(1));
            await transaction.ProduceStateAsync(store.Local.Changelog, checkpointKey, checkpoint,
                context.CancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task CommitAsync()
    {
        _active = false;
        foreach (var store in _stores.Values.SelectMany(stores => stores.Values))
        {
            foreach (var (key, value) in store.Changes)
            {
                var rawKey = Convert.FromBase64String(key);
                if (value is null)
                {
                    await store.Local.ApplyDeleteAsync(rawKey).ConfigureAwait(false);
                }
                else
                {
                    await store.Local.ApplyAsync(rawKey, value).ConfigureAwait(false);
                }
            }
            store.Local.Checkpoints[context.Topic] = checked(context.Offset + 1);
        }
    }

    internal void Close()
    {
        _active = false;
        Rollback();
    }
}

internal sealed class BufferedTaskStore(
    RecoveredTaskStore local,
    StreamStateMessage message,
    int attempt) : ITaskKafkaStore
{
    private readonly Dictionary<string, byte[]?> _changes = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    internal RecoveredTaskStore Local { get; } = local;
    internal IReadOnlyDictionary<string, byte[]?> Changes => _changes;
    public IServiceProvider ServiceProvider => Local.ServiceProvider;
    public string StoreName => Local.StoreName;
    public StreamTaskId TaskId => Local.TaskId;

    public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        message.CheckActive(Local, attempt);
        var copy = value.ToArray();
        lock (_gate)
        {
            _changes[Convert.ToBase64String(key)] = copy;
        }
        return ValueTask.FromResult(copy.ToArray());
    }

    public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key)
    {
        message.CheckActive(Local, attempt);
        var encoded = Convert.ToBase64String(key);
        lock (_gate)
        {
            var value = _changes.TryGetValue(encoded, out var changed) ? changed : Local.Items.GetValueOrDefault(encoded);
            return ValueTask.FromResult(value?.ToArray());
        }
    }

    public ValueTask RemoveAsync(ReadOnlyMemory<byte> key)
    {
        message.CheckActive(Local, attempt);
        lock (_gate)
        {
            _changes[Convert.ToBase64String(key.Span)] = null;
        }
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<byte[]> GetItems()
    {
        message.CheckActive(Local, attempt);
        Dictionary<string, byte[]> snapshot;
        lock (_gate)
        {
            snapshot = new(Local.Items, StringComparer.Ordinal);
            foreach (var (key, value) in _changes)
            {
                if (value is null)
                {
                    snapshot.Remove(key);
                }
                else
                {
                    snapshot[key] = value;
                }
            }
        }
        foreach (var value in snapshot.Values)
        {
            message.CheckActive(Local, attempt);
            yield return value.ToArray();
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public ValueTask ClearAsync() => throw LifecycleError();
    public ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value) => throw LifecycleError();
    public ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key) => throw LifecycleError();
    private static StreamStateException LifecycleError() => new("Restore and clear operations are owned by the recovery runtime.");
}

internal sealed class RecoveredTaskStore(ITaskKafkaStore local, TopicPartition changelog) : ITaskKafkaStore
{
    internal Dictionary<string, byte[]> Items { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, long> Checkpoints { get; } = new(StringComparer.Ordinal);
    internal TopicPartition Changelog { get; } = changelog;
    internal bool Active { get; set; } = true;
    public IServiceProvider ServiceProvider => local.ServiceProvider;
    public string StoreName => local.StoreName;
    public StreamTaskId TaskId => local.TaskId;

    public async ValueTask ClearAsync()
    {
        await local.ClearAsync().ConfigureAwait(false);
        Items.Clear();
        Checkpoints.Clear();
    }

    public async ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value)
    {
        if (key.Length == 0)
        {
            throw new StreamStateException("Changelog contains an invalid state key.");
        }
        if (key.Span[0] == 0 && value.Length == sizeof(long))
        {
            var offset = BinaryPrimitives.ReadInt64BigEndian(value.Span);
            if (offset < 0)
            {
                throw new StreamStateException("Changelog contains an invalid checkpoint.");
            }
            Checkpoints[Encoding.UTF8.GetString(key.Span[1..])] = offset;
        }
        else if (key.Span[0] == 1)
        {
            await ApplyAsync(key[1..], value).ConfigureAwait(false);
        }
        else
        {
            throw new StreamStateException("Changelog contains an invalid state record.");
        }
    }

    internal async ValueTask ApplyAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value)
    {
        await local.RestoreUpsertAsync(key, value).ConfigureAwait(false);
        Items[Convert.ToBase64String(key.Span)] = value.ToArray();
    }

    internal async ValueTask ApplyDeleteAsync(ReadOnlyMemory<byte> key)
    {
        await local.RestoreDeleteAsync(key).ConfigureAwait(false);
        Items.Remove(Convert.ToBase64String(key.Span));
    }

    public async ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key)
    {
        if (key.Length == 0 || key.Span[0] != 1)
        {
            throw new StreamStateException("Changelog contains an invalid tombstone.");
        }
        await ApplyDeleteAsync(key[1..]).ConfigureAwait(false);
    }

    public ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) => throw new NotSupportedException();
    public ValueTask RemoveAsync(ReadOnlyMemory<byte> key) => throw new NotSupportedException();
    public ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key) => ValueTask.FromResult(Items.GetValueOrDefault(Convert.ToBase64String(key))?.ToArray());
    public IAsyncEnumerable<byte[]> GetItems() => local.GetItems();
}
