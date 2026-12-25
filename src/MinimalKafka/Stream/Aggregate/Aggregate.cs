namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Represents an aggregate snapshot with its current state and the last applied offset.
/// </summary>
/// <remarks>Useful for event-sourced workflows that track processing position alongside state.</remarks>
/// <typeparam name="TState">The type of the aggregate state.</typeparam>
/// <param name="State">The current aggregate state.</param>
/// <param name="LastOffset">The offset of the last event applied to the aggregate state.</param>
/// <param name="Partition">The partition of the last applied event. Offsets are only comparable within one partition.</param>
public sealed record Aggregate<TState>(TState State, long LastOffset, int Partition = 0);
