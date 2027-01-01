using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class GoProcessor
{
    public static void MapGo<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        builder.MapStream<Guid, AppCommand>("game-go")
            .Into((context, playerId, command) =>
                context.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                    new AdventureEvent(null, playerId, command)));
    }
}
