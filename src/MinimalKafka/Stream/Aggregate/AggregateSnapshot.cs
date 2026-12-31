namespace MinimalKafka.Stream.Aggregate;

/// <summary>An aggregate state, its revision, and its per-topic-partition checkpoints.</summary>
/// <typeparam name="TState">Aggregate state type.</typeparam>
/// <param name="State">An isolated state value.</param>
/// <param name="Revision">The monotonically increasing state revision.</param>
/// <param name="Offsets">The last applied offset for each input topic and partition.</param>
public sealed record AggregateSnapshot<TState>(
    TState State,
    long Revision,
    IReadOnlyDictionary<AggregatePartition, long> Offsets);

/// <summary>Identifies an input Kafka topic partition.</summary>
/// <param name="Topic">The physical input topic.</param>
/// <param name="Partition">The input partition.</param>
public readonly record struct AggregatePartition(string Topic, int Partition);
