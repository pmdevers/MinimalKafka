using KafkaAdventure.Configuration;
using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class CommandProcessor
{
    public static void MapCommand<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        AdventureRecovery.NameIfEnabled(builder, builder.MapStream<Guid, AppCommand>("game-commands"), "adventure-commands")
            .Branch(x =>
            {
                x.Branch((_, value) => value.Command is Commands.Go or Commands.Look or Commands.Take or Commands.Say
                        or Commands.Inventory or Commands.Help or Commands.Echo,
                    (context, playerId, command) =>
                        context.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                            new AdventureEvent(null, playerId, command)));
                x.DefaultBranch((context, playerId, command) =>
                    context.ProduceAsync("game-response", playerId,
                        new AppResponse(command.Command, "Unknown Command")));
            });
    }
}
