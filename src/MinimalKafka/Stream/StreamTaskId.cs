namespace MinimalKafka.Stream;

/// <summary>Identifies a stream task by its topology and input partition.</summary>
public readonly record struct StreamTaskId
{
    /// <summary>Creates a task identifier for a topology partition.</summary>
    /// <param name="topologyId">The topology that owns the task.</param>
    /// <param name="partition">The partition number owned by the task.</param>
    public StreamTaskId(string topologyId, int partition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topologyId);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        TopologyId = topologyId;
        Partition = partition;
    }

    /// <summary>The topology that owns the task.</summary>
    public string TopologyId { get; }

    /// <summary>The partition number owned by the task.</summary>
    public int Partition { get; }
}
