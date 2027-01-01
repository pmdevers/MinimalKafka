using Confluent.Kafka;
using KafkaAdventure.Domain;
using KafkaAdventure.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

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
        app.MapGo();
        app.MapLook();
        app.MapAdventure();

        var manager = new StreamTaskManager(provider.GetRequiredService<StreamTopologyRegistry>());
        manager.Assign([
            new TopicPartition("game-locations", 0),
            new TopicPartition("game-commands", 0),
            new TopicPartition("game-look", 0),
            new TopicPartition("game-go", 0),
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
            Assert.Equal(command.Command == Commands.Look ? "game-look" : "game-go", routed.Topic);
            Assert.Equal(playerId, routed.Key);
            await ForwardAsync(routed.Topic, playerId, Assert.IsType<AppCommand>(routed.Value));
        }

        var beach = new Location { Id = 1, Name = "Beach", Description = "On the beach", Exits = new() { ["north"] = 2 } };
        var cave = new Location { Id = 2, Name = "Cave", Description = "In the cave", Exits = new() { ["south"] = 1, ["east"] = 3 } };
        await ForwardAsync("game-locations", beach.Id, beach);
        await ForwardAsync("game-locations", cave.Id, cave);

        await CommandAsync(first, new AppCommand(Commands.Look, []));
        Assert.Contains(producer.Messages, m => m.Topic == "game-response" && Equals(m.Key, first)
            && m.Value is AppResponse { Reponse: "On the beach" });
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
