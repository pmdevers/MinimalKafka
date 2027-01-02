using KafkaAdventure.Domain;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class AdventureProcessor
{
    public const string Topic = "game-world";
    public const string Key = "world";

    public static void MapAdventure<TBuilder>(this TBuilder builder)
        where TBuilder : IApplicationBuilder
    {
        builder.MapStream<string, AdventureEvent>(Topic)
            .Into(ProcessAsync);
    }

    private static async Task ProcessAsync(StreamContext context, string _, AdventureEvent value)
    {
        var locations = context.GetTopicStore("locations");
        if (value.Location is { } location)
        {
            await locations.AddOrUpdateAsync(location.Id, location);
            return;
        }

        if (value.PlayerId is not { } playerId || value.Command is not { } command)
        {
            throw new InvalidOperationException("Adventure events must contain a location or a player command.");
        }

        var positions = context.GetTopicStore("player-positions");
        var position = await positions.FindByKeyAsync<Guid, PlayerPosition>(playerId);
        var locationId = position?.LocationId ?? 1;
        var current = await locations.FindByKeyAsync<int, Location>(locationId);
        if (current is null)
        {
            await RespondAsync(context, playerId, command.Command, "No location is available yet.");
            return;
        }

        if (command.Command == Commands.Look)
        {
            if (position is null)
            {
                await SetPositionAsync(context, positions, playerId, current);
            }

            await RespondAsync(context, playerId, command.Command, current.Description);
            foreach (var exit in current.Exits)
            {
                await RespondAsync(context, playerId, command.Command, $"[{exit.Key}]");
            }
        }
        else if (command.Command == Commands.Go)
        {
            var direction = command.Args.FirstOrDefault();
            if (direction is null || !current.Exits.TryGetValue(direction, out var destinationId))
            {
                await RespondAsync(context, playerId, command.Command, "You can't go that way.");
                return;
            }

            var destination = await locations.FindByKeyAsync<int, Location>(destinationId);
            if (destination is null)
            {
                await RespondAsync(context, playerId, command.Command, "That location is not available yet.");
                return;
            }

            await SetPositionAsync(context, positions, playerId, destination);
            await RespondAsync(context, playerId, command.Command, $"You moved {direction}");
        }
        else
        {
            throw new InvalidOperationException($"Unsupported adventure command '{command.Command}'.");
        }
    }

    private static async Task SetPositionAsync(StreamContext context, ITaskKafkaStore positions, Guid playerId, Location location)
    {
        var position = new PlayerPosition(playerId, location.Id);
        await positions.AddOrUpdateAsync(playerId, position);
        await context.ProduceAsync("game-player-position", playerId, position);
        await context.ProduceAsync("game-player-location", playerId, location);
    }

    private static Task RespondAsync(StreamContext context, Guid playerId, Commands command, string message) =>
        context.ProduceAsync("game-response", playerId, new AppResponse(command, message));
}
