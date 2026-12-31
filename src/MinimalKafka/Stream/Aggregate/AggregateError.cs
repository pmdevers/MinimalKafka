using System.Text.Json.Serialization;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Represents an error produced while processing an event in an aggregate stream.
/// </summary>
/// <remarks>Use this record to capture contextual error details for diagnostics and retry workflows.</remarks>
/// <param name="Key">Identifies the aggregate associated with the error.</param>
/// <param name="EventName">Specifies the name of the event that caused the error.</param>
/// <param name="ErrorMessage">Describes the error that occurred.</param>
/// <param name="Offset">Indicates the stream offset at which the error occurred.</param>
/// <param name="Timestamp">Specifies when the error occurred, in UTC.</param>
/// <param name="Partition">The partition of the event that caused the error. Offsets are only unique within a partition.</param>
[method: JsonConstructor]
public sealed record AggregateError(string Key, string EventName, string ErrorMessage, long Offset, DateTime Timestamp, int Partition)
{
    /// <summary>The error message published when no state exists and <see cref="AggregateProcessorOptions.CreateMissingState"/> is disabled.</summary>
    public const string MissingStateMessage = "Missing State";

    /// <summary>Creates an error for partition 0. Keeps callers of the five-parameter constructor compatible.</summary>
    /// <param name="Key">Identifies the aggregate associated with the error.</param>
    /// <param name="EventName">Specifies the name of the event that caused the error.</param>
    /// <param name="ErrorMessage">Describes the error that occurred.</param>
    /// <param name="Offset">Indicates the stream offset at which the error occurred.</param>
    /// <param name="Timestamp">Specifies when the error occurred, in UTC.</param>
    public AggregateError(string Key, string EventName, string ErrorMessage, long Offset, DateTime Timestamp)
        : this(Key, EventName, ErrorMessage, Offset, Timestamp, 0)
    {
    }

    /// <summary>Deconstructs the error without its partition.</summary>
    /// <param name="Key">Identifies the aggregate associated with the error.</param>
    /// <param name="EventName">The name of the event that caused the error.</param>
    /// <param name="ErrorMessage">Describes the error that occurred.</param>
    /// <param name="Offset">The stream offset at which the error occurred.</param>
    /// <param name="Timestamp">When the error occurred, in UTC.</param>
    public void Deconstruct(out string Key, out string EventName, out string ErrorMessage, out long Offset, out DateTime Timestamp)
    {
        Key = this.Key;
        EventName = this.EventName;
        ErrorMessage = this.ErrorMessage;
        Offset = this.Offset;
        Timestamp = this.Timestamp;
    }
}

