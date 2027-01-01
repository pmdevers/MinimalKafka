using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class LocationProcessor
{
    public static void MapLocations<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        builder.MapStream<int, Location>("game-locations")
            .Into((context, _, location) =>
                context.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                    new AdventureEvent(location, null, null)));
    }
}
