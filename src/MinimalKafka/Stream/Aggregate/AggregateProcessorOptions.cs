namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Provides configuration options for aggregate processing.
/// </summary>
/// <remarks>Specifies the event, state, and error topics, and whether missing aggregate state is created.</remarks>
public class AggregateProcessorOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether missing state should be created.
    /// </summary>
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