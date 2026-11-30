using Microsoft.Extensions.Options;
using MinimalKafka.Producing;

namespace MinimalKafka.Aggregates.Projections;

/// <summary>Loads state, applies an event, persists the result and publishes state or errors.</summary>
public sealed class AggregateProcessor<TKey, TEvent, TState>(
    IAggregateStateStore<TKey, TState> store,
    IEventApplier<TState> applier,
    IOptions<ProjectionOptions> options)
    where TKey : notnull
    where TEvent : notnull
{
    private readonly ProjectionOptions _options = options.Value;

    /// <summary>Processes a single event. Events at or below the stored offset are skipped.</summary>
    public async Task Process(
        IKafkaProducer producer,
        TKey key,
        TEvent @event,
        long offset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producer);

        var stored = await store.Load(key, cancellationToken);

        if (stored is not null && offset <= stored.LastOffset)
        {
            return;
        }

        var current = stored is null ? default : stored.State;
        var result = stored is null && !_options.CreateMissingState
            ? ApplyResult<TState>.Fail("Aggregate does not exist")
            : applier.Apply(current, @event);

        if (!result.Success || result.State is null)
        {
            await producer.ProduceAsync(
                _options.ErrorTopic,
                key,
                new AggregateError(
                    key.ToString()!,
                    @event.GetType().Name,
                    result.Error ?? "Event could not be applied",
                    offset,
                    DateTime.UtcNow),
                cancellationToken: cancellationToken);
            return;
        }

        await store.Save(key, result.State, offset, cancellationToken);
        await producer.ProduceAsync(_options.StateTopic, key, result.State, cancellationToken: cancellationToken);
    }
}
