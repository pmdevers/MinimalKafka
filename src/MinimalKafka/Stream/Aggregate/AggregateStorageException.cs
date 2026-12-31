namespace MinimalKafka.Stream.Aggregate;

/// <summary>Indicates that aggregate storage is unavailable or not configured for atomic outbox processing.</summary>
public sealed class AggregateStorageException : InvalidOperationException
{
    /// <summary>Creates a storage exception.</summary>
    public AggregateStorageException(string message) : base(message) { }

    /// <summary>Creates a storage exception with its underlying cause.</summary>
    public AggregateStorageException(string message, Exception innerException) : base(message, innerException) { }
}
