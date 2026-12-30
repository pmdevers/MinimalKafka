using Microsoft.AspNetCore.Builder;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>Provides the typed topic mapping generated for a keyed aggregate projector.</summary>
public interface IAggregateProjectorMapping
{
    /// <summary>Maps the projector to its configured event topic.</summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="config">Configures the event, state, and error topics.</param>
    /// <returns>A projector builder for the projector's event topic.</returns>
    static abstract ProjectorBuilder MapProjector(IApplicationBuilder builder, Action<AggregateProcessorOptions>? config);
}
