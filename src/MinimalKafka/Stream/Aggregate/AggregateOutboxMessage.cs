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
    AggregatePartition Source, long Offset)
{
    /// <summary>
    /// The serialized value to publish instead of <see cref="State"/>, or <see langword="null"/> to publish the
    /// state. Stores must persist it with the message.
    /// </summary>
    public AggregateOutboxPayload? Payload { get; init; }
}

/// <summary>A transformed state, serialized when it was committed so that any instance can publish it.</summary>
/// <param name="Value">The serialized message value.</param>
/// <param name="EventType">The value of the event type header.</param>
/// <param name="Headers">Headers added by the serializer, if any.</param>
public sealed record AggregateOutboxPayload(
    byte[] Value, string EventType, IReadOnlyDictionary<string, byte[]?>? Headers = null);
