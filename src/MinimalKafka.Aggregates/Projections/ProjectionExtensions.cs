using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;

namespace MinimalKafka.Aggregates.Projections;

/// <summary>Extension methods for registering and mapping aggregate state projections.</summary>
public static class ProjectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the projection processor and options. The store and applier must be registered by the application.</summary>
        public IServiceCollection AddKafkaStateProjection<TKey, TEvent, TState>(Action<ProjectionOptions> configure)
            where TKey : notnull
            where TEvent : notnull
        {
            ArgumentNullException.ThrowIfNull(configure);

            services.AddOptions<ProjectionOptions>().Configure(configure);
            services.AddSingleton<AggregateProcessor<TKey, TEvent, TState>>();
            return services;
        }
    }

    extension(IApplicationBuilder builder)
    {
        /// <summary>Maps the configured source topic to the aggregate projection processor.</summary>
        public void MapProjection<TKey, TEvent, TState>(string sourceTopic)
            where TKey : notnull
            where TEvent : notnull
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceTopic);

            builder.MapStream<TKey, TEvent>(sourceTopic).Into((context, key, @event) =>
            {
                var processor = context.RequestServices.GetRequiredService<AggregateProcessor<TKey, TEvent, TState>>();
                return processor.Process(
                    context.Producer,
                    key,
                    @event,
                    context.KafkaContext.ConsumeResult.Offset.Value,
                    context.CancellationToken);
            });
        }
    }
}
