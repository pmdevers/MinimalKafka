using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>Configures how aggregate stores persist keys, states and pending output.</summary>
public sealed class AggregateStorageOptions
{
    /// <summary>
    /// The JSON serializer options used for persisted data, independent of the message serializer.
    /// Fields are included by default, so that keys such as value tuples stay distinct.
    /// </summary>
    public JsonSerializerOptions Json { get; set; } = new() { IncludeFields = true };
}

/// <summary>Extension methods for configuring aggregate storage.</summary>
public static class AggregateStorageBuilderExtensions
{
    extension(IMinimalKafkaBuilder builder)
    {
        /// <summary>
        /// Configures the JSON serializer options of aggregate stores. Changing how existing keys or states
        /// are written requires a data migration.
        /// </summary>
        public IMinimalKafkaBuilder WithAggregateStorageJson(Action<JsonSerializerOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);
            builder.Services.Configure<AggregateStorageOptions>(options => configure(options.Json));
            return builder;
        }
    }
}
