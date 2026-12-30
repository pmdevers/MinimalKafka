using Microsoft.AspNetCore.Builder;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;

namespace MinimalKafka;

/// <summary>Extension methods for mapping Kafka topics in an application builder.</summary>
public static class KafkaConsumerApplicationBuilderExtensions
{
    extension<T>(T builder)
        where T : IApplicationBuilder
    {
        /// <summary>
        /// Registers a topic handler and returns a builder for topic-specific configuration.
        /// </summary>
        /// <param name="topic">The Kafka topic name.</param>
        /// <param name="handler">The delegate that handles consumed messages for the topic.</param>
        /// <returns>A <see cref="TopicBuilder"/> for further topic configuration.</returns>
        public TopicBuilder MapTopic(string topic, Delegate handler)
        {
            var topicName = builder.ApplicationServices.GetRequiredService<ITopicNamingConvention>().Apply(topic);
            var registration = builder.ApplicationServices.GetRequiredService<TopicRegistry>()
                .Add(topicName, handler);

            return new TopicBuilder(registration);
        }

        /// <summary>
        /// Registers a pre-bound consumer delegate for a topic. Used by source-generated interceptors of
        /// <c>MapTopic</c> so handler binding does not require reflection.
        /// </summary>
        /// <param name="topic">The Kafka topic name.</param>
        /// <param name="handler">The consumer delegate that handles consumed messages for the topic.</param>
        /// <returns>A <see cref="TopicBuilder"/> for further topic configuration.</returns>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public TopicBuilder MapConsumer(string topic, ConsumerDelegate handler)
        {
            var topicName = builder.ApplicationServices.GetRequiredService<ITopicNamingConvention>().Apply(topic);
            var registration = builder.ApplicationServices.GetRequiredService<TopicRegistry>()
                .Add(topicName, handler);

            return new TopicBuilder(registration);
        }
    }
}
