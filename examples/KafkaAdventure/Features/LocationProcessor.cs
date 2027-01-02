using KafkaAdventure.Configuration;
using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class LocationProcessor
{
    public static void MapLocations<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        AdventureRecovery.NameIfEnabled(builder, builder.MapStream<int, Location>("game-locations"), "adventure-locations")
            .Into((context, _, location) =>
                context.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                    new AdventureEvent(location, null, null)));
    }
}
