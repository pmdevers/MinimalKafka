namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Stores aggregate snapshots and their pending output in the same transaction.
/// </summary>
/// <remarks>
/// Implementations must isolate loaded state and pending messages from caller mutations, compare
/// revisions atomically, and persist the snapshot and output together. Successful commits must survive
/// process failure for durable processing. Pending messages must be returned in commit order, retaining
/// their identifiers across retries and restarts. The dispatch lease must coordinate all application
/// instances sharing the store while the lease remains active. A publish can complete after an ambiguous
/// failure or lost lease, so downstream consumers requiring ordered state must reject stale revisions.
/// Input records for each topic partition must be processed in offset order; no ordering is implied between different partitions.
/// Keys must have stable equality and hash codes while stored.
/// Pending messages must keep their <see cref="AggregateOutboxMessage{TKey, TState}.Payload"/>.
/// </remarks>
/// <typeparam name="TKey">Aggregate key type.</typeparam>
/// <typeparam name="TState">Aggregate state type.</typeparam>
public interface IAggregateStore<TKey, TState>
{
    /// <summary>Loads an isolated snapshot suitable for mutation by a projector.</summary>
    Task<AggregateSnapshot<TState>?> LoadAsync(TKey key, CancellationToken cancellationToken);

    /// <summary>Atomically compares the revision and stores isolated copies of the snapshot and pending output.</summary>
    /// <remarks>A null expected revision means the aggregate must not already exist. A conflict throws
    /// <see cref="AggregateConcurrencyException"/> without changing either state or output.</remarks>
    Task CommitAsync(TKey key, AggregateSnapshot<TState> snapshot, long? expectedRevision,
        AggregateOutboxMessage<TKey, TState> output, CancellationToken cancellationToken);

    /// <summary>Acquires exclusive dispatch access to this store across all application instances.</summary>
    /// <remarks>Hold the lease until publishing and acknowledging a message are complete. A provider
    /// must coordinate leases across its instances; a lost connection can release a lease while a publish
    /// is still in flight, so consumers must use the message revision to reject stale output.</remarks>
    Task<IAsyncDisposable> AcquireDispatchLeaseAsync(CancellationToken cancellationToken);

    /// <summary>Returns an isolated copy of the oldest pending output without removing it.</summary>
    Task<AggregateOutboxMessage<TKey, TState>?> GetPendingAsync(CancellationToken cancellationToken);

    /// <summary>Removes the identified oldest pending output after it has been published successfully.</summary>
    Task CompleteAsync(Guid id, CancellationToken cancellationToken);
}
