namespace MinimalKafka.Stream;

/// <summary>
/// Stores stream records locally for joins and projections.
/// </summary>
public interface IKafkaStore
{
    /// <summary>The application service provider associated with this store.</summary>
    IServiceProvider ServiceProvider { get; }

    /// <summary>The legacy topic name, or the logical store name for a task-scoped store.</summary>
    string TopicName { get; }

    /// <summary>Adds or replaces a value for the specified serialized key.</summary>
    ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

    /// <summary>Finds a stored value by its serialized key.</summary>
    ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key);

    /// <summary>Removes the value associated with the specified serialized key, if present.</summary>
    ValueTask RemoveAsync(ReadOnlyMemory<byte> key);

    /// <summary>Returns all stored values for the topic.</summary>
    IAsyncEnumerable<byte[]> GetItems();
}

/// <summary>
/// Local state owned by a single topology task. Restore operations must never emit changelog records.
/// The supplied backends perform normal writes locally as well; changelog production is not yet integrated.
/// The caller is responsible for serializing keys and values and coordinating replay.
/// </summary>
public interface ITaskKafkaStore : IKafkaStore
{
    /// <summary>The logical store name.</summary>
    string StoreName => TopicName;

    /// <summary>The task that owns this store.</summary>
    StreamTaskId TaskId { get; }

    /// <summary>
    /// Removes all local entries in this store without emitting changelog records. Call while task
    /// processing and other writes are stopped, before replay; retry if clearing fails.
    /// </summary>
    ValueTask ClearAsync() => throw new NotSupportedException("This task store does not support clearing local state.");

    /// <summary>Applies a changelog value directly to local state without producing a record.</summary>
    ValueTask RestoreUpsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value);

    /// <summary>Applies a changelog tombstone directly to local state without producing a record.</summary>
    ValueTask RestoreDeleteAsync(ReadOnlyMemory<byte> key);
}

/// <summary>
/// Creates local stream stores.
/// </summary>
public interface IKafkaStoreFactory : IDisposable
{
    /// <summary>The application service provider associated with this factory.</summary>
    IServiceProvider ServiceProvider { get; }

    /// <summary>Temporary legacy per-topic adapter for callers not yet bound to tasks.</summary>
    IKafkaStore GetStore(string topicName);

    /// <summary>
    /// Gets local state isolated by store name and task within the configured backend/application namespace.
    /// The factory owns the store lifetime. Unsupported custom factories must implement this explicitly.
    /// </summary>
    ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId) =>
        throw new NotSupportedException("This store factory does not support task-scoped stores.");
}
