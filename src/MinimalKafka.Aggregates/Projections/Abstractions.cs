namespace MinimalKafka.Aggregates.Projections;

/// <summary>An aggregate state together with the offset of the last event applied to it.</summary>
public sealed record StoredAggregate<TState>(TState State, long LastOffset);

/// <summary>Application-owned persistence for projected aggregate state.</summary>
public interface IAggregateStateStore<TKey, TState>
{
    /// <summary>Loads the stored aggregate, or null when none exists.</summary>
    Task<StoredAggregate<TState>?> Load(TKey key, CancellationToken cancellationToken);

    /// <summary>Persists the aggregate state and the offset of the event that produced it.</summary>
    Task Save(TKey key, TState state, long offset, CancellationToken cancellationToken);
}

/// <summary>Business logic for applying an event to an aggregate state.</summary>
public interface IEventApplier<TState>
{
    /// <summary>Applies the event to the current state (null when the aggregate does not exist yet).</summary>
    ApplyResult<TState> Apply(TState? currentState, object @event);
}

/// <summary>The outcome of applying an event.</summary>
public sealed record ApplyResult<TState>(bool Success, TState? State, string? Error)
{
    /// <summary>Creates a successful result.</summary>
    public static ApplyResult<TState> Ok(TState state) => new(true, state, null);

    /// <summary>Creates a failed result.</summary>
    public static ApplyResult<TState> Fail(string error) => new(false, default, error);
}

/// <summary>Published to the error topic when an event cannot be applied.</summary>
public sealed record AggregateError(
    string AggregateId,
    string EventType,
    string Reason,
    long Offset,
    DateTime Timestamp);

/// <summary>Options for a state projection.</summary>
public sealed class ProjectionOptions
{
    /// <summary>The topic events are consumed from.</summary>
    public string SourceTopic { get; set; } = string.Empty;

    /// <summary>The topic updated state snapshots are published to.</summary>
    public string StateTopic { get; set; } = string.Empty;

    /// <summary>The topic <see cref="AggregateError"/> messages are published to.</summary>
    public string ErrorTopic { get; set; } = string.Empty;

    /// <summary>When false, events for an aggregate without stored state are rejected.</summary>
    public bool CreateMissingState { get; set; } = true;
}
