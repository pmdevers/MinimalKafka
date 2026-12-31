namespace MinimalKafka.Stream.Aggregate;

/// <summary>Thrown by an <see cref="IAggregateStore{TKey, TState}"/> when the stored aggregate changed since it was loaded.</summary>
/// <param name="message">Describes the conflict.</param>
public sealed class AggregateConcurrencyException(string message) : InvalidOperationException(message);
