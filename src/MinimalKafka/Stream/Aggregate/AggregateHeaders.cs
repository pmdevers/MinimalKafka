namespace MinimalKafka.Stream.Aggregate;

/// <summary>Kafka headers used by aggregate event producers and projectors.</summary>
public static class AggregateHeaders
{
    /// <summary>The runtime event type name used to select a projector handler.</summary>
    public const string EventTypeHeaderName = "x-event-type";

    /// <summary>
    /// Reads the event type from the Kafka headers.
    /// </summary>
    /// <param name="headers">The Kafka headers to read.</param>
    /// <returns>The event type, or <c>null</c> if the header is not present.</returns>
    public static string? ReadEventType(KafkaHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        return headers.Get(EventTypeHeaderName);
    }

    /// <summary>
    /// Determines whether the headers contain an event type.
    /// </summary>
    /// <param name="headers">The Kafka headers to search.</param>
    /// <returns>true if the headers contain the event type; otherwise, false.</returns>
    public static bool ContainsEventType(KafkaHeaders headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        return headers.Contains(EventTypeHeaderName);
    }

    /// <summary>
    /// Sets the event type header.
    /// </summary>
    /// <param name="headers">The Kafka headers to update.</param>
    /// <param name="eventType">The event type to set.</param>
    public static void SetEventType(KafkaHeaders headers, string eventType)
    {
        ArgumentNullException.ThrowIfNull(headers);
        headers.Set(EventTypeHeaderName, eventType);
    }
}
