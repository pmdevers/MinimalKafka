namespace MinimalKafka.Stream;

/// <summary>
/// Local state owned by a single topology task. Restore operations must never emit changelog records.
/// Without opt-in state recovery, writes are local only. With recovery enabled, the runtime supplies
/// attempt-scoped buffered handles and coordinates transactional changelog production and replay.
/// The caller is responsible for serializing keys and values.
/// </summary>
public interface ITaskKafkaStore
{
    /// <summary>The application service provider associated with this store.</summary>
    IServiceProvider ServiceProvider { get; }

    /// <summary>The logical store name.</summary>
    string StoreName { get; }

    /// <summary>The task that owns this store.</summary>
    StreamTaskId TaskId { get; }

    /// <summary>Adds or replaces a value for the specified serialized key.</summary>
    ValueTask<byte[]> AddOrUpdate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

    /// <summary>Finds a stored value by its serialized key.</summary>
    ValueTask<byte[]?> FindByKeyAsync(ReadOnlySpan<byte> key);

    /// <summary>Removes the value associated with the specified serialized key, if present.</summary>
    ValueTask RemoveAsync(ReadOnlyMemory<byte> key);

    /// <summary>Returns all values in this store.</summary>
    IAsyncEnumerable<byte[]> GetItems();

    /// <summary>
    /// Removes all local entries in this store without emitting changelog records. Call while task
    /// processing and other writes are stopped, before replay; retry if clearing fails.
    /// </summary>
    ValueTask ClearAsync();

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

    /// <summary>
    /// Gets local state isolated by store name and task within the configured backend/application namespace.
    /// The factory owns the store lifetime.
    /// </summary>
    ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId);
}
