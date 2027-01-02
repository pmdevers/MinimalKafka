using KafkaAdventure.Configuration;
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
        AdventureRecovery.NameIfEnabled(builder, builder.MapStream<string, AdventureEvent>(Topic), "adventure-world")
            .Into(ProcessAsync);
    }

    private static async Task ProcessAsync(StreamContext context, string _, AdventureEvent value)
    {
        var locations = context.GetTopicStore("locations");
        if (value.Location is { } location)
        {
            location.Items ??= [];
            await locations.AddOrUpdateAsync(location.Id, location);
            return;
        }

        if (value.PlayerId is not { } playerId || value.Command is not { } command)
        {
            throw new InvalidOperationException("Adventure events must contain a location or a player command.");
        }

        if (command.Command == Commands.Help)
        {
            await RespondAsync(context, playerId, command.Command,
                "Commands: go [direction], look, take [item], say [words], inventory, echo [message], help");
            return;
        }

        if (command.Command == Commands.Echo)
        {
            await RespondAsync(context, playerId, command.Command, string.Join(" ", command.Args));
            return;
        }

        var inventories = context.GetTopicStore("player-inventories");
        if (command.Command == Commands.Inventory)
        {
            var inventory = await inventories.FindByKeyAsync<Guid, PlayerInventory>(playerId);
            await RespondAsync(context, playerId, command.Command, inventory is null || inventory.Items.Count == 0
                ? "Your inventory is empty."
                : $"Inventory: {string.Join(", ", inventory.Items)}");
            return;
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

            if (current.Items.Count > 0)
            {
                await RespondAsync(context, playerId, command.Command, $"Items: {string.Join(", ", current.Items)}");
            }

            if (current.Quest is { } quest)
            {
                await RespondAsync(context, playerId, command.Command, quest.Prompt);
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
        else if (command.Command == Commands.Take)
        {
            var requested = string.Join(" ", command.Args).Trim();
            if (requested.Length == 0)
            {
                await RespondAsync(context, playerId, command.Command, "Take what?");
                return;
            }

            var item = current.Items.Find(name => string.Equals(name, requested, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                await RespondAsync(context, playerId, command.Command, "That item is not available here.");
                return;
            }

            var inventory = await inventories.FindByKeyAsync<Guid, PlayerInventory>(playerId)
                ?? new PlayerInventory(playerId, []);
            current.Items.Remove(item);
            inventory.Items.Add(item);
            await locations.AddOrUpdateAsync(current.Id, current);
            await inventories.AddOrUpdateAsync(playerId, inventory);
            await RespondAsync(context, playerId, command.Command, $"You took {item}.");
        }
        else if (command.Command == Commands.Say)
        {
            if (current.Quest is not { } quest)
            {
                await RespondAsync(context, playerId, command.Command, "Your words fade into the silence.");
                return;
            }

            var answer = string.Join(" ", command.Args)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var expected = quest.Answer.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!string.Equals(string.Join(" ", answer), string.Join(" ", expected), StringComparison.OrdinalIgnoreCase))
            {
                await RespondAsync(context, playerId, command.Command, "The chamber remains silent.");
                return;
            }

            var quests = context.GetTopicStore("player-quests");
            var progress = await quests.FindByKeyAsync<Guid, PlayerQuestProgress>(playerId)
                ?? new PlayerQuestProgress(playerId, []);
            if (progress.CompletedQuests.Contains(quest.Id, StringComparer.Ordinal))
            {
                await RespondAsync(context, playerId, command.Command, "You have already solved this mystery.");
                return;
            }

            progress.CompletedQuests.Add(quest.Id);
            await quests.AddOrUpdateAsync(playerId, progress);
            await RespondAsync(context, playerId, command.Command, quest.Success);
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
