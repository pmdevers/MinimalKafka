namespace MinimalKafka.Stream.Aggregate;

/// <summary>A pending aggregate state publication.</summary>
/// <typeparam name="TKey">Aggregate key type.</typeparam>
/// <typeparam name="TState">Aggregate state type.</typeparam>
/// <param name="Id">Stable identifier reused when publishing is retried.</param>
/// <param name="Topic">The logical destination topic.</param>
/// <param name="Key">The aggregate key.</param>
/// <param name="State">The state to publish.</param>
/// <param name="Revision">The snapshot revision.</param>
/// <param name="CorrelationId">The source message correlation ID, if present.</param>
/// <param name="Source">The source topic and partition.</param>
/// <param name="Offset">The source offset.</param>
public sealed record AggregateOutboxMessage<TKey, TState>(
    Guid Id, string Topic, TKey Key, TState State, long Revision, string? CorrelationId,
    AggregatePartition Source, long Offset);
