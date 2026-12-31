using Microsoft.Extensions.DependencyInjection;

namespace MinimalKafka.Stream.Aggregate;


/// <summary>
/// Processes incoming values for an aggregate key by loading state, applying updates, persisting the new state, and
/// publishing the outcome.
/// </summary>
/// <remarks>Skips previously applied offsets per input topic partition. Successful state transitions and pending
/// output are saved atomically through <see cref="IAggregateStore{TKey, TState}"/>; errors are published to
/// the configured error topic. A separate dispatcher publishes pending state.</remarks>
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
    /// <remarks>If the checkpoint for the input topic and partition is at least the current offset, processing is
    /// skipped. Concurrency conflicts are retried up to three times, then propagated.</remarks>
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

        var partition = new AggregatePartition(context.Topic, context.Partition);
        var attempt = 0;
        while (true)
        {
            AggregateSnapshot<TState>? stored;
            try
            {
                stored = await store.LoadAsync(key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsStorageFailure(exception, cancellationToken))
            {
                throw new AggregateStorageException("Failed to load aggregate state.", exception);
            }
            if (stored is not null && (stored.Revision <= 0 || stored.Offsets is null || stored.Offsets.Count == 0 ||
                stored.Offsets.Keys.Any(item => string.IsNullOrWhiteSpace(item.Topic))))
            {
                throw new AggregateStorageException("Aggregate snapshot is missing a valid revision or source checkpoints; migrate or rebuild it before processing.");
            }
            if (stored is not null && stored.Offsets.TryGetValue(partition, out var offset) && context.Offset <= offset)
            {
                return;
            }

            var current = stored is null ? default : stored.State;
            var result = stored is null && !options.CreateMissingState
                ? ApplyResults<TState>.Fail(AggregateError.MissingStateMessage)
                : await projector.ApplyAsync(context, key, current, cancellationToken).ConfigureAwait(false);

            if (!result.Success || result.State is null)
            {
                await PublishErrorAsync(context, key, eventTypeName,
                    result.Message ?? "Event failed to apply", cancellationToken).ConfigureAwait(false);
                return;
            }

            var offsets = stored is null
                ? new Dictionary<AggregatePartition, long>()
                : new Dictionary<AggregatePartition, long>(stored.Offsets);
            offsets[partition] = context.Offset;
            var revision = checked((stored?.Revision ?? 0) + 1);
            var snapshot = new AggregateSnapshot<TState>(result.State, revision, offsets);
            var correlationId = string.IsNullOrWhiteSpace(context.CorrelationId) ? Guid.NewGuid().ToString("D") : context.CorrelationId;
            // Transformed here, so that an instance without the transform cannot publish the full state.
            var registry = context.RequestServices.GetService<AggregateOutboxRegistry>();
            var transform = registry?.FindTransform<TState>(typeof(TKey), options.StateTopic);
            var payload = transform is null
                ? null
                : await transform.SerializeAsync(context.RequestServices, registry!.ResolveTopic(options.StateTopic),
                    result.State, cancellationToken).ConfigureAwait(false);
            var output = new AggregateOutboxMessage<TKey, TState>(
                Guid.NewGuid(), options.StateTopic, key, result.State, revision, correlationId, partition, context.Offset)
            {
                Payload = payload
            };
            try
            {
                await store.CommitAsync(key, snapshot, stored?.Revision, output, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (AggregateConcurrencyException) when (++attempt < 3)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception exception) when (IsStorageFailure(exception, cancellationToken))
            {
                throw new AggregateStorageException("Failed to commit aggregate state and outbox message.", exception);
            }
        }
    }

    // A store timeout can also surface as OperationCanceledException, without the message being canceled.
    private static bool IsStorageFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not AggregateConcurrencyException &&
        !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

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

