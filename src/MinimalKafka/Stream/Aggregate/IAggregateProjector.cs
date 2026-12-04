namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Defines a contract for applying non-null values to a state and producing application results.
/// </summary>
/// <remarks>Implementations define how input values are interpreted and how state transitions are represented in <see cref="ApplyResults{TState}"/>.
/// </remarks>
/// <typeparam name="TState">The type of state being updated.</typeparam>
public interface IAggregateProjector<TState>
{
    /// <summary>
    /// Applies a non-null value to the current state and produces the resulting state transition.
    /// </summary>
    /// <param name="current">The current state, or null when no state is available.</param>
    /// <param name="context">Provides the topic, headers, format and serializer services.</param>
    /// <param name="cancellationToken">The token used to cancel deserialization.</param>
    /// <returns>An <see cref="ApplyResults{TState}"/> describing the outcome of applying the value.</returns>
    Task<ApplyResults<TState>> ApplyAsync(KafkaContext context, TState? current, CancellationToken cancellationToken);
}
