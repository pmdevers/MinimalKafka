using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;

namespace MinimalKafka.Stream;

/// <summary>
/// Extension methods for mapping stream-processing topologies.
/// </summary>
public static class KafkaStreamApplicationBuilderExtensions
{
    extension(IApplicationBuilder builder)
    {
        /// <summary>
        /// Maps a Kafka topic as a strongly typed stream source.
        /// </summary>
        public StreamSourceBuilder<TKey, TValue> MapStream<TKey, TValue>(string topic)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);

            var topicName = builder.ApplicationServices.GetRequiredService<ITopicNamingConvention>().Apply(topic);
            var topicRegistry = builder.ApplicationServices.GetRequiredService<TopicRegistry>();
            var topologyCompiler = builder.ApplicationServices.GetRequiredService<StreamTopologyCompiler>();
            return new StreamSourceBuilder<TKey, TValue>(builder, topicRegistry, topologyCompiler, topicName);
        }
    }
}
