namespace MinimalKafka.Stream.Aggregate;

/// <summary>Provides typed aggregate event processing for a keyed projector.</summary>
/// <typeparam name="TKey">The aggregate key type.</typeparam>
/// <typeparam name="TState">The aggregate state type.</typeparam>
public interface IAggregateProjector<TKey, TState>
    where TKey : notnull
{
    /// <summary>Applies an event to the current state for the specified key.</summary>
    /// <param name="context">Provides message metadata and services.</param>
    /// <param name="key">Identifies the aggregate state.</param>
    /// <param name="current">The current state, or null when no state is available.</param>
    /// <param name="cancellationToken">The token used to cancel deserialization.</param>
    /// <returns>The resulting state transition.</returns>
    Task<ApplyResults<TState>> ApplyAsync(KafkaContext context, TKey key, TState? current, CancellationToken cancellationToken);

    /// <summary>Processes an event for the specified aggregate key.</summary>
    /// <param name="context">Provides message metadata and services.</param>
    /// <param name="key">Identifies the aggregate state.</param>
    /// <param name="options">Configures aggregate processing.</param>
    /// <param name="cancellationToken">The token used to cancel processing.</param>
    /// <returns>A task representing the processing operation.</returns>
    Task ProcessAsync(KafkaContext context, TKey key, AggregateProcessorOptions options, CancellationToken cancellationToken);
}
