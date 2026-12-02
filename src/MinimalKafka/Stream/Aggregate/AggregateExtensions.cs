using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Attributes;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Provides extension methods for mapping aggregate processors to topics in an application builder.
/// </summary>
/// <remarks>Uses the application service provider to resolve aggregate processors and connect topic routes to
/// aggregate event handling.</remarks>
public static class AggregateExtensions
{
    extension(KafkaContext context)
    {
        /// <summary>Deserializes the message value using the topic's configured format.</summary>
        /// <typeparam name="T">The event type.</typeparam>
        /// <param name="cancellationToken">The token used to cancel deserialization.</param>
        /// <returns>The deserialized event.</returns>
        public Task<T> Deserialize<T>(CancellationToken cancellationToken)
        {
            var payload = context.Value ?? throw new InvalidOperationException("Aggregate event payload is null.");
            return AggregateEventDeserializer.DeserializeAsync<T>(context, payload, cancellationToken);
        }
    }

    extension(IApplicationBuilder builder)
    {
        /// <summary>
        /// Maps a topic to the aggregate processor for the specified key and state. Event payloads use the topic's
        /// configured serializer and carry their runtime type name in <see cref="AggregateHeaders.EventTypeHeaderName"/>.
        /// </summary>
        /// <typeparam name="TKey">The type of the message key.</typeparam>
        /// <typeparam name="TState">The type of the aggregate state.</typeparam>
        /// <param name="topicName">The name of the topic to map.</param>
        /// <param name="config"></param>
        /// <returns>A <see cref="TopicBuilder"/> configured to process messages from the specified topic.</returns>
        public TopicBuilder MapProjector<TKey, TState>(string topicName, Action<AggregateProcessorOptions>? config = default)
            where TKey : notnull
            where TState : notnull
        {
            return builder.MapTopic(topicName, (KafkaContext context, [FromKey] TKey key, CancellationToken cancellationToken) =>
            {
                var o = new AggregateProcessorOptions();
                config?.Invoke(o);
                var processor = ActivatorUtilities.CreateInstance<AggregateProcessor<TKey, TState>>(context.RequestServices, o);

                return processor.ProcessAsync(context, key, cancellationToken);
            });
        }
    }
}