using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class LookProccessor
{
    public static void MapLook<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        builder.MapStream<Guid, AppCommand>("game-look")
            .Into((context, playerId, command) =>
                context.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                    new AdventureEvent(null, playerId, command)));
    }
}
