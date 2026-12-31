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
        /// <summary>Maps a generated keyed projector to its configured event topic.</summary>
        /// <typeparam name="TProjector">The projector type, constructed for each message.</typeparam>
        /// <param name="config">Configures the required event, state, and error topics.</param>
        /// <returns>A projector builder for the projector's event topic.</returns>
        public ProjectorBuilder MapProjector<TProjector>(Action<AggregateProcessorOptions>? config = default)
            where TProjector : IAggregateProjectorMapping
        {
            return TProjector.MapProjector(builder, config);
        }

        /// <summary>Maps a projector with explicitly specified key and state types.</summary>
        /// <typeparam name="TKey">The Kafka message and aggregate store key type.</typeparam>
        /// <typeparam name="TState">The aggregate state type.</typeparam>
        /// <typeparam name="TProjector">The projector type, constructed for each message.</typeparam>
        /// <param name="config">Configures the required event, state, and error topics.</param>
        /// <returns>A projector builder for the projector's event topic.</returns>
        public ProjectorBuilder MapProjector<TKey, TState, TProjector>(Action<AggregateProcessorOptions>? config = default)
            where TKey : notnull
            where TState : notnull
            where TProjector : class, IAggregateProjector<TKey, TState>
        {
            var options = new AggregateProcessorOptions();
            config?.Invoke(options);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.EventsTopic);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.StateTopic);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.ErrorTopic);

            var topic = builder.MapTopic(options.EventsTopic, async (KafkaContext context, [FromKey] TKey key, CancellationToken cancellationToken) =>
            {
                // Resolved before the projector, which may depend on the store, so that a failure bypasses dead-lettering.
                IAggregateStore<TKey, TState> store;
                try
                {
                    store = context.RequestServices.GetRequiredService<IAggregateStore<TKey, TState>>();
                }
                catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    throw new AggregateStorageException("Failed to resolve the aggregate store.", exception);
                }

                var projector = ActivatorUtilities.CreateInstance<TProjector>(context.RequestServices);
                try
                {
                    var processor = new AggregateProcessor<TKey, TState>(store, projector, options);
                    await processor.ProcessAsync(context, key, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (projector is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    }
                    else if (projector is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            });
            builder.ApplicationServices.GetRequiredService<AggregateOutboxRegistry>()
                .Add(new AggregateOutboxRegistration<TKey, TState>());
            return new ProjectorBuilder(
                topic.Registration, typeof(TKey), typeof(TState), options.StateTopic, builder.ApplicationServices);
        }
    }
}