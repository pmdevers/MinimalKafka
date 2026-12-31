namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Provides configuration options for aggregate processing.
/// </summary>
/// <remarks>Specifies the event, state, and error topics, and whether missing aggregate state is created.</remarks>
public class AggregateProcessorOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether an event for an aggregate without stored state is applied.
    /// </summary>
    /// <remarks>When <see langword="true"/> the projector receives <see langword="null"/> (or <see langword="default"/> for value-type states)
    /// as the current state, so use a nullable or reference state to tell a new aggregate apart from an existing one. When <see langword="false"/>
    /// the event is not applied and an <see cref="AggregateError"/> with <see cref="AggregateError.MissingStateMessage"/> is published.</remarks>
    public bool CreateMissingState { get; set; } = true;

    /// <summary>
    /// Gets or sets the Kafka topic used for processing errors.
    /// </summary>
    public string ErrorTopic { get; set; } = default!;

    /// <summary>
    /// Gets or sets the Kafka topic used for aggregate state output.
    /// </summary>
    public string StateTopic { get; set; } = default!;

    /// <summary>
    /// Gets or sets the event topic.
    /// </summary>
    public string EventsTopic { get; set; } = default!;
}