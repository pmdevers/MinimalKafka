namespace MinimalKafka.Stream.Aggregate;

/// <summary>Deserializes aggregate event payloads for generated projectors.</summary>
public static class AggregateEventDeserializer
{
    /// <summary>Deserializes a payload using the message's configured format and the handler's event type.</summary>
    /// <typeparam name="TEvent">The projector handler's event type.</typeparam>
    /// <param name="context">Provides the topic, headers, format and serializer services.</param>
    /// <param name="payload">The serialized event payload.</param>
    /// <param name="cancellationToken">The token used to cancel deserialization.</param>
    /// <returns>The deserialized event.</returns>
    public static async Task<TEvent> DeserializeAsync<TEvent>(KafkaContext context, byte[] payload, CancellationToken cancellationToken)
    {
        var value = await StreamSerialization.DeserializeAsync(
            context.RequestServices, payload, typeof(TEvent), context.Topic, context.Headers, context.Format, cancellationToken)
            .ConfigureAwait(false);
        return value is TEvent typedValue
            ? typedValue
            : throw new InvalidOperationException($"The message payload could not be deserialized as aggregate event type '{typeof(TEvent).FullName}'.");
    }
}
