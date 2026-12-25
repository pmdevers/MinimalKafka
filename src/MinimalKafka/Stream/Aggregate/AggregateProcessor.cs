using Microsoft.Extensions.DependencyInjection;

namespace MinimalKafka.Stream.Aggregate;


/// <summary>
/// Processes incoming values for an aggregate key by loading state, applying updates, persisting the new state, and
/// publishing the outcome.
/// </summary>
/// <remarks>Skips processing when the incoming offset is not newer than the stored offset. When apply fails or no
/// state is produced, publishes an error record to the configured error topic; otherwise saves state and publishes it
/// to the configured output topic.</remarks>
/// <typeparam name="TKey">The aggregate key type.</typeparam>
/// <typeparam name="TState">The aggregate state type.</typeparam>
/// <param name="store">Provides aggregate state persistence and offset tracking.</param>
/// <param name="projector">Applies an incoming value to the current state and returns the apply result.</param>
/// <param name="options">Supplies processing options, including topics and missing-state behavior.</param>
public sealed class AggregateProcessor<TKey, TState>(
    IAggregateStore<TKey, TState> store,
    IAggregateProjector<TKey, TState> projector,
    AggregateProcessorOptions options)
    where TKey : notnull
{

    /// <summary>
    /// Processes an event by loading the current aggregate state, applying the incoming value, and publishing either
    /// the updated state or an error message.
    /// </summary>
    /// <remarks>If a stored offset is greater than or equal to the current offset, processing is skipped to
    /// avoid reprocessing older or duplicate messages.</remarks>
    /// <param name="context">Provides Kafka metadata and producer access used to enforce offset ordering and publish output messages.</param>
    /// <param name="key">Identifies the aggregate state to load and persist.</param>
    /// <param name="cancellationToken">Propagates notification that the operation should be canceled.</param>
    /// <returns>A task that represents the asynchronous processing operation.</returns>
    public async Task ProcessAsync(KafkaContext context, TKey key, CancellationToken cancellationToken)
    {
        var eventTypeName = AggregateHeaders.ReadEventType(context.Headers);
        if (string.IsNullOrWhiteSpace(eventTypeName))
        {
            await PublishErrorAsync(
                context,
                key,
                string.Empty,
                $"Aggregate event header '{AggregateHeaders.EventTypeHeaderName}' is missing or empty.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var stored = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (stored is not null && stored.Partition == context.Partition && context.Offset <= stored.LastOffset)
        {
            return;
        }

        var current = stored is null ? default : stored.State;
        ApplyResults<TState> result;
        if (stored is null && !options.CreateMissingState)
        {
            result = ApplyResults<TState>.Fail(AggregateError.MissingStateMessage);
        }
        else
        {
            result = await projector.ApplyAsync(context, key, current, cancellationToken).ConfigureAwait(false);
        }

        if (!result.Success || result.State is null)
        {
            await PublishErrorAsync(
                context,
                key,
                eventTypeName,
                result.Message ?? "Event failed to apply",
                cancellationToken).ConfigureAwait(false);

            return;
        }

        // Publish before saving: a crash in between replays the event (at-least-once) instead of losing the output.
        await context.Producer.ProduceAsync(
            options.StateTopic,
            key,
            result.State,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await store.SaveAsync(key, result.State, context.Offset, context.Partition, stored?.LastOffset, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishErrorAsync(KafkaContext context, TKey key, string eventTypeName, string message, CancellationToken cancellationToken)
    {
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        await context.Producer.ProduceAsync(
            options.ErrorTopic,
            key,
            new AggregateError(
                key.ToString() ?? string.Empty,
                eventTypeName,
                message,
                context.Offset,
                timeProvider.GetUtcNow().UtcDateTime,
                context.Partition),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

