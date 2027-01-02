using Confluent.Kafka;
using KafkaAdventure.Domain;
using KafkaAdventure.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;
using System.Text.Json;

namespace MinimalKafka.Tests;

public class KafkaAdventureTests
{
    [Fact]
    public async Task SingleWorldTask_ProcessesLocationsAndKeepsPlayersIndependent()
    {
        var producer = new RecordingProducer();
        var services = new ServiceCollection();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.MapLocations();
        app.MapCommand();
        app.MapAdventure();

        var manager = new StreamTaskManager(provider.GetRequiredService<StreamTopologyRegistry>());
        manager.Assign([
            new TopicPartition("game-locations", 0),
            new TopicPartition("game-commands", 0),
            new TopicPartition(AdventureProcessor.Topic, 2)
        ]);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        async Task ProcessAsync<TKey, TValue>(string topic, int partition, TKey key, TValue value)
        {
            var headers = new KafkaHeaders();
            var message = new Message<byte[], byte[]>
            {
                Key = await StreamSerialization.SerializeAsync(provider, topic, key, headers, null, CancellationToken.None),
                Value = await StreamSerialization.SerializeAsync(provider, topic, value, headers, null, CancellationToken.None),
                Headers = headers.AsConfluentHeaders()
            };
            var result = new ConsumeResult<byte[], byte[]> { Topic = topic, Partition = partition, Message = message };
            await manager.ProcessAsync(result, new KafkaContext(result, producer, provider, CancellationToken.None));
        }

        async Task ForwardAsync<TKey, TValue>(string topic, TKey key, TValue value)
        {
            var count = producer.Messages.Count;
            await ProcessAsync(topic, 0, key, value);
            var forwarded = Assert.Single(producer.Messages.Skip(count));
            Assert.Equal(AdventureProcessor.Topic, forwarded.Topic);
            Assert.Equal(AdventureProcessor.Key, forwarded.Key);
            await ProcessAsync(AdventureProcessor.Topic, 2, AdventureProcessor.Key, Assert.IsType<AdventureEvent>(forwarded.Value));
        }

        async Task CommandAsync(Guid playerId, AppCommand command)
        {
            var count = producer.Messages.Count;
            await ProcessAsync("game-commands", 0, playerId, command);
            var routed = Assert.Single(producer.Messages.Skip(count));
            Assert.Equal(AdventureProcessor.Topic, routed.Topic);
            Assert.Equal(AdventureProcessor.Key, routed.Key);
            await ProcessAsync(AdventureProcessor.Topic, 2, AdventureProcessor.Key, Assert.IsType<AdventureEvent>(routed.Value));
        }

        var beach = new Location { Id = 1, Name = "Beach", Description = "On the beach", Exits = new() { ["north"] = 2 }, Items = ["brass key"] };
        var cave = new Location { Id = 2, Name = "Cave", Description = "In the cave", Exits = new() { ["south"] = 1, ["east"] = 3 } };
        await ForwardAsync("game-locations", beach.Id, beach);
        await ForwardAsync("game-locations", cave.Id, cave);

        await CommandAsync(first, new AppCommand(Commands.Look, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "On the beach" });
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "Items: brass key" });
        await CommandAsync(first, new AppCommand(Commands.Inventory, []));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "Your inventory is empty." });
        await CommandAsync(first, new AppCommand(Commands.Take, []));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "Take what?" });
        await CommandAsync(first, new AppCommand(Commands.Take, ["BRASS", "key"]));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "You took brass key." });
        await CommandAsync(second, new AppCommand(Commands.Take, ["brass", "key"]));
        Assert.Contains(producer.Messages, m => Equals(m.Key, second)
            && m.Value is AppResponse { Reponse: "That item is not available here." });
        await CommandAsync(first, new AppCommand(Commands.Inventory, []));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "Inventory: brass key" });
        await CommandAsync(second, new AppCommand(Commands.Inventory, []));
        Assert.Contains(producer.Messages, m => Equals(m.Key, second)
            && m.Value is AppResponse { Reponse: "Your inventory is empty." });
        await CommandAsync(first, new AppCommand(Commands.Echo, ["hello", "world"]));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "hello world" });
        await CommandAsync(first, new AppCommand(Commands.Help, []));
        Assert.Contains(producer.Messages, m => Equals(m.Key, first)
            && m.Value is AppResponse response && response.Reponse.Contains("inventory", StringComparison.Ordinal));
        await CommandAsync(first, new AppCommand(Commands.Go, ["north"]));
        Assert.Contains(producer.Messages, m => m.Topic == "game-player-position" && Equals(m.Key, first)
            && m.Value is PlayerPosition { LocationId: 2 });
        await CommandAsync(second, new AppCommand(Commands.Look, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, second)
            && m.Value is AppResponse { Reponse: "On the beach" });
        await CommandAsync(first, new AppCommand(Commands.Go, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "You can't go that way." });
        await CommandAsync(first, new AppCommand(Commands.Go, ["east"]));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "That location is not available yet." });
        await CommandAsync(first, new AppCommand(Commands.Look, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "In the cave" });
        cave.Description = "An updated cave";
        await ForwardAsync("game-locations", cave.Id, cave);
        await CommandAsync(first, new AppCommand(Commands.Look, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "An updated cave" });
    }

    [Fact]
    public async Task WorldTask_RespondsWhenStartingLocationIsNotAvailable()
    {
        var producer = new RecordingProducer();
        var services = new ServiceCollection();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.MapAdventure();
        var manager = new StreamTaskManager(provider.GetRequiredService<StreamTopologyRegistry>());
        manager.Assign([new TopicPartition(AdventureProcessor.Topic, 0)]);
        var playerId = Guid.NewGuid();
        var headers = new KafkaHeaders();
        var value = new AdventureEvent(null, playerId, new AppCommand(Commands.Look, []));
        var result = new ConsumeResult<byte[], byte[]>
        {
            Topic = AdventureProcessor.Topic,
            Partition = 0,
            Message = new Message<byte[], byte[]>
            {
                Key = await StreamSerialization.SerializeAsync(provider, AdventureProcessor.Topic, AdventureProcessor.Key, headers, null, CancellationToken.None),
                Value = await StreamSerialization.SerializeAsync(provider, AdventureProcessor.Topic, value, headers, null, CancellationToken.None),
                Headers = headers.AsConfluentHeaders()
            }
        };

        await manager.ProcessAsync(result, new KafkaContext(result, producer, provider, CancellationToken.None));

        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, playerId)
            && m.Value is AppResponse { Reponse: "No location is available yet." });
        Assert.DoesNotContain(producer.Messages, m => m.Topic == "game-player-position");
    }

    [Fact]
    public async Task EvermereStory_IsConnectedAndCanBeSolvedIndependently()
    {
        using var resource = typeof(Location).Assembly.GetManifestResourceStream("KafkaAdventure.Locations.json");
        Assert.NotNull(resource);
        var locations = JsonSerializer.Deserialize<List<Location>>(resource,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(locations);
        var map = locations.ToDictionary(location => location.Id);
        Assert.Contains(1, map.Keys);
        Assert.All(locations, location => Assert.All(location.Exits.Values, destination => Assert.Contains(destination, map.Keys)));
        Assert.All(locations, location => Assert.All(location.Exits.Values,
            destination => Assert.Contains(location.Id, map[destination].Exits.Values)));
        var items = locations.SelectMany(location => location.Items).ToArray();
        Assert.True(items.Length >= 10);
        Assert.Equal(items.Length, items.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var visited = new HashSet<int> { 1 };
        var pending = new Queue<int>();
        pending.Enqueue(1);
        while (pending.TryDequeue(out var current))
        {
            foreach (var destination in map[current].Exits.Values)
            {
                if (visited.Add(destination))
                {
                    pending.Enqueue(destination);
                }
            }
        }
        Assert.Equal(map.Count, visited.Count);

        var producer = new RecordingProducer();
        var services = new ServiceCollection();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.MapCommand();
        app.MapAdventure();
        var manager = new StreamTaskManager(provider.GetRequiredService<StreamTopologyRegistry>());
        manager.Assign([new TopicPartition("game-commands", 0), new TopicPartition(AdventureProcessor.Topic, 0)]);

        async Task ProcessAsync<TKey, TValue>(string topic, TKey key, TValue value)
        {
            var headers = new KafkaHeaders();
            var message = new Message<byte[], byte[]>
            {
                Key = await StreamSerialization.SerializeAsync(provider, topic, key, headers, null, CancellationToken.None),
                Value = await StreamSerialization.SerializeAsync(provider, topic, value, headers, null, CancellationToken.None),
                Headers = headers.AsConfluentHeaders()
            };
            var result = new ConsumeResult<byte[], byte[]> { Topic = topic, Partition = 0, Message = message };
            await manager.ProcessAsync(result, new KafkaContext(result, producer, provider, CancellationToken.None));
        }

        foreach (var location in locations)
        {
            await ProcessAsync(AdventureProcessor.Topic, AdventureProcessor.Key, new AdventureEvent(location, null, null));
        }

        async Task<string[]> CommandAsync(Guid player, Commands command, params string[] args)
        {
            var start = producer.Messages.Count;
            await ProcessAsync("game-commands", player, new AppCommand(command, args));
            var forwarded = Assert.Single(producer.Messages.Skip(start));
            Assert.Equal(AdventureProcessor.Topic, forwarded.Topic);
            await ProcessAsync(AdventureProcessor.Topic, AdventureProcessor.Key, Assert.IsType<AdventureEvent>(forwarded.Value));
            return producer.Messages.Skip(start + 1)
                .Where(message => message.Topic == "game-response")
                .Select(message => Assert.IsType<AppResponse>(message.Value).Reponse)
                .ToArray();
        }

        async Task WalkAsync(Guid player, int from, int to)
        {
            var steps = new Dictionary<int, (int Previous, string Direction)>();
            var queue = new Queue<int>();
            queue.Enqueue(from);
            steps[from] = (from, "");
            while (queue.TryDequeue(out var current) && !steps.ContainsKey(to))
            {
                foreach (var exit in map[current].Exits)
                {
                    if (steps.TryAdd(exit.Value, (current, exit.Key)))
                    {
                        queue.Enqueue(exit.Value);
                    }
                }
            }
            Assert.Contains(to, steps.Keys);
            var directions = new Stack<string>();
            for (var current = to; current != from; current = steps[current].Previous)
            {
                directions.Push(steps[current].Direction);
            }
            foreach (var direction in directions)
            {
                Assert.Equal([$"You moved {direction}"], await CommandAsync(player, Commands.Go, direction));
            }
        }

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await WalkAsync(first, 1, 13);
        Assert.Contains(await CommandAsync(first, Commands.Look), text => text.Contains("LET", StringComparison.Ordinal));
        Assert.Equal(["You took waterproof journal."], await CommandAsync(first, Commands.Take, "waterproof", "journal"));
        Assert.Equal(["Inventory: waterproof journal"], await CommandAsync(first, Commands.Inventory));
        await WalkAsync(first, 13, 16);
        Assert.Contains(await CommandAsync(first, Commands.Look), text => text.Contains("SPRING", StringComparison.Ordinal));
        await WalkAsync(first, 16, 19);
        Assert.Contains(await CommandAsync(first, Commands.Look), text => text.Contains("RETURN", StringComparison.Ordinal));
        await WalkAsync(first, 19, 25);
        Assert.Contains(await CommandAsync(first, Commands.Look), text => text.Contains("Use 'say'", StringComparison.Ordinal));
        Assert.Equal(["The chamber remains silent."], await CommandAsync(first, Commands.Say, "wrong"));
        Assert.Contains("Quest complete.", Assert.Single(await CommandAsync(first, Commands.Say, "LET", "spring", "return")));
        Assert.Equal(["You have already solved this mystery."], await CommandAsync(first, Commands.Say, "let", "spring", "return"));

        await WalkAsync(second, 1, 13);
        Assert.Equal(["That item is not available here."], await CommandAsync(second, Commands.Take, "waterproof", "journal"));
        await WalkAsync(second, 13, 25);
        Assert.Contains("Quest complete.", Assert.Single(await CommandAsync(second, Commands.Say, "let", "spring", "return")));
    }

    private sealed class RecordingProducer : IKafkaProducer
    {
        public List<(string Topic, object? Key, object? Value)> Messages { get; } = [];

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic, TKey key, TValue value, KafkaHeaders? headers = null, string? format = null,
            CancellationToken cancellationToken = default)
        {
            Messages.Add((topic, key, value));
            return Task.FromResult(new DeliveryResult<byte[], byte[]>());
        }
    }
}
