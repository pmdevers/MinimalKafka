namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Provides operations to load and persist aggregate state by key.
/// </summary>
/// <remarks>Implementations should use the provided offset to enforce optimistic concurrency when persisting
/// state.</remarks>
/// <typeparam name="TKey">The type of the aggregate key.</typeparam>
/// <typeparam name="TState">The type of the aggregate state.</typeparam>
public interface IAggregateStore<TKey, TState>
{
    /// <summary>
    /// Asynchronously gets the aggregate identified by the specified key.
    /// </summary>
    /// <param name="key">The key that identifies the aggregate to retrieve.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the aggregate for the specified key,
    /// or <see langword="null"/> if no aggregate is found.</returns>
    Task<Aggregate<TState>?> GetAsync(TKey key, CancellationToken cancellationToken);

    /// <summary>
    /// Asynchronously saves the specified state for a key at the given offset.
    /// </summary>
    /// <param name="key">The key that identifies the state entry to save.</param>
    /// <param name="state">The state value to save.</param>
    /// <param name="offset">The offset associated with the saved state.</param>
    /// <param name="partition">The partition the offset belongs to.</param>
    /// <param name="expectedOffset">The offset of the state that was loaded before applying the event, or <see langword="null"/> when no state existed.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <exception cref="AggregateConcurrencyException">Thrown when the stored offset no longer matches <paramref name="expectedOffset"/>.</exception>
    /// <returns>A task that represents the asynchronous save operation.</returns>
    Task SaveAsync(TKey key, TState state, long offset, int partition, long? expectedOffset, CancellationToken cancellationToken);

}
