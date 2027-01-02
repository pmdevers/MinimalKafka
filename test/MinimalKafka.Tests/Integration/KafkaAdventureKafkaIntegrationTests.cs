using System.Text.Json;
using System.Text.Json.Serialization;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using KafkaAdventure.Domain;
using KafkaAdventure.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Producing;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using Testcontainers.Kafka;

namespace MinimalKafka.Tests.Integration;

[Collection("Kafka integration")]
public sealed class KafkaAdventureKafkaIntegrationTests : IAsyncLifetime
{
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.5.12")
        .WithName($"minimalkafka-adventure-{Guid.NewGuid():N}")
        .Build();

    public Task InitializeAsync() => _kafka.StartAsync();

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();

    [KafkaIntegrationFact]
    public async Task CommandsStayOrderedAndFreshHostRestoresSharedInventory()
    {
        var group = $"adventure-{Guid.NewGuid():N}";
        var recovery = new StreamStateRecoveryOptions
        {
            Enabled = true,
            ApplicationId = group,
            StoreNames = ["game-commands", "game-world", "locations", "player-positions", "player-inventories", "player-quests"],
            RestoreTimeout = TimeSpan.FromSeconds(30)
        };
        using var admin = new AdminClientBuilder(new AdminClientConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress()
        }).Build();
        await admin.CreateTopicsAsync(
            new[] { "game-commands", "game-world", "game-response", "game-player-position", "game-player-location" }
                .Select(name => Topic(name))
                .Concat(new[] { "adventure-commands", "adventure-world" }
                    .SelectMany(topology => recovery.StoreNames.Select(store =>
                        Topic(recovery.GetChangelogTopicForNamedTopology(topology, store), compact: true)))));

        using var responses = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            GroupId = $"observer-{group}",
            EnableAutoCommit = false,
            IsolationLevel = IsolationLevel.ReadCommitted
        }).Build();
        responses.Assign(new TopicPartitionOffset("game-response", 0, Offset.Beginning));
        var firstPlayer = Guid.NewGuid();
        var secondPlayer = Guid.NewGuid();

        using (var first = CreateHost())
        {
            await first.StartAsync();
            var producer = first.Services.GetRequiredService<IKafkaProducer>();
            await producer.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                new AdventureEvent(new Location
                {
                    Id = 1, Name = "Beach", Description = "Beach", Exits = new() { ["north"] = 2 }
                }, null, null));
            await producer.ProduceAsync(AdventureProcessor.Topic, AdventureProcessor.Key,
                new AdventureEvent(new Location
                {
                    Id = 2, Name = "Cave", Description = "Cave", Exits = [], Items = ["brass key"],
                    Quest = new LocationQuest
                    {
                        Id = "bell", Prompt = "Speak the words.", Answer = "remember the light", Success = "The bell rings."
                    }
                }, null, null));
            await WaitForOffsetAsync("game-world", 2);

            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Go, ["north"]));
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Look, []));
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Take, ["brass", "key"]));
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Say, ["remember", "the", "light"]));
            var messages = ReadResponses(4, response => response.Reponse is "You moved north" or "Cave" or "You took brass key." or "The bell rings.");
            Assert.Equal(["You moved north", "Cave", "You took brass key.", "The bell rings."], messages);
            await WaitForOffsetAsync("game-world", 6);
            await first.StopAsync();
        }

        using (var second = CreateHost())
        {
            await second.StartAsync();
            var producer = second.Services.GetRequiredService<IKafkaProducer>();
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Inventory, []));
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Look, []));
            await producer.ProduceAsync("game-commands", firstPlayer, new AppCommand(Commands.Say, ["remember", "the", "light"]));
            var restored = ReadResponses(3, response => response.Reponse is "Inventory: brass key" or "Cave" or "You have already solved this mystery.");
            Assert.Equal(["Inventory: brass key", "Cave", "You have already solved this mystery."], restored);

            await producer.ProduceAsync("game-commands", secondPlayer, new AppCommand(Commands.Go, ["north"]));
            await producer.ProduceAsync("game-commands", secondPlayer, new AppCommand(Commands.Take, ["brass", "key"]));
            await producer.ProduceAsync("game-commands", secondPlayer, new AppCommand(Commands.Say, ["remember", "the", "light"]));
            var other = ReadResponses(3, response => response.Reponse is "You moved north" or "That item is not available here." or "The bell rings.");
            Assert.Equal(["You moved north", "That item is not available here.", "The bell rings."], other);
            await second.StopAsync();
        }

        IHost CreateHost()
        {
            var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddMinimalKafka(builder => builder
                    .WithGroupId(group)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithJsonSerializer(configureSerializer: options =>
                        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)))
                    .WithConfiguration(options =>
                    {
                        options.Common["bootstrap.servers"] = _kafka.GetBootstrapAddress();
                        options.Consumer["allow.auto.create.topics"] = "false";
                        options.StateRecovery = recovery;
                    })))
                .Build();
            var app = new ApplicationBuilder(host.Services);
            app.MapCommand();
            app.MapAdventure();
            return host;
        }

        async Task WaitForOffsetAsync(string topic, long expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (true)
            {
                try
                {
                    var offsets = await admin.ListConsumerGroupOffsetsAsync(
                        [new ConsumerGroupTopicPartitions(group, [new TopicPartition(topic, 0)])],
                        new ListConsumerGroupOffsetsOptions { RequestTimeout = TimeSpan.FromSeconds(5) });
                    if (offsets.Single().Partitions.Single().Offset.Value >= expected)
                    {
                        return;
                    }
                }
                catch (KafkaException ex) when (
                    ex.Error.Code == ErrorCode.GroupLoadInProgress ||
                    (ex.Error.Code == ErrorCode.Local_BadMsg &&
                     ex.Error.Reason.Contains("Coordinator load in progress", StringComparison.Ordinal))) { }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
        }

        List<string> ReadResponses(int expected, Func<AppResponse, bool> predicate)
        {
            var result = new List<string>();
            var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            json.Converters.Add(new JsonStringEnumConverter());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (result.Count < expected)
            {
                var message = responses.Consume(timeout.Token);
                var response = JsonSerializer.Deserialize<AppResponse>(message.Message.Value, json)!;
                if (predicate(response))
                {
                    result.Add(response.Reponse);
                }
            }
            return result;
        }
    }

    private static TopicSpecification Topic(string name, bool compact = false) => new()
    {
        Name = name,
        NumPartitions = 1,
        ReplicationFactor = 1,
        Configs = compact ? new Dictionary<string, string> { ["cleanup.policy"] = "compact" } : null
    };
}
