using KafkaAdventure.Configuration;
using KafkaAdventure.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Storage.RocksDB;

namespace MinimalKafka.Tests;

public class KafkaAdventureRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NameIfEnabled_PreservesSourceAndSelectsTopologyIdentity(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddMinimalKafka(builder => builder.WithConfiguration(options => options.StateRecovery.Enabled = enabled));
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        var source = app.MapStream<string, string>("game-commands");

        Assert.Same(source, AdventureRecovery.NameIfEnabled(app, source, "adventure-commands"));
        source.Into((_, _, _) => Task.CompletedTask);
        var actual = Assert.Single(provider.GetRequiredService<StreamTopologyRegistry>().Topologies);

        var baselineServices = new ServiceCollection();
        baselineServices.AddMinimalKafka();
        using var baselineProvider = baselineServices.BuildServiceProvider();
        var baseline = new ApplicationBuilder(baselineProvider).MapStream<string, string>("game-commands");
        if (enabled)
        {
            baseline.WithTopologyName("adventure-commands");
        }
        baseline.Into((_, _, _) => Task.CompletedTask);
        var expected = Assert.Single(baselineProvider.GetRequiredService<StreamTopologyRegistry>().Topologies);
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(enabled ? "adventure-commands" : null, actual.Name);
    }

    [Fact]
    public void NameIfEnabled_WithoutHostConfiguration_PreservesUnnamedMapping()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        var source = app.MapStream<string, string>("game-commands");

        Assert.Same(source, AdventureRecovery.NameIfEnabled(app, source, "adventure-commands"));
        source.Into((_, _, _) => Task.CompletedTask);
        Assert.Null(Assert.Single(provider.GetRequiredService<StreamTopologyRegistry>().Topologies).Name);
    }

    [Fact]
    public void DefaultConfiguration_PreservesLegacyGroupAndUnnamedTopology()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kafka:StateRecovery:Enabled"] = "true"
        });
        builder.AddServiceConfigs(NullLogger.Instance);
        using var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<KafkaOptions>>().Value;

        Assert.False(options.StateRecovery.Enabled);
        Assert.Equal(AppDomain.CurrentDomain.FriendlyName + "-test", options.CreateConsumerConfig().GroupId);
        AdventureRecovery.NameIfEnabled(app, app.MapStream<string, string>("game-commands"), "adventure-commands")
            .Into((_, _, _) => Task.CompletedTask);
        Assert.Null(Assert.Single(app.Services.GetRequiredService<StreamTopologyRegistry>().Topologies).Name);
    }

    [Fact]
    public void EnabledConfiguration_UsesStableGroupAndActualPhysicalStoreNames()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KafkaAdventure:Recovery:Enabled"] = "true",
            ["KafkaAdventure:Recovery:ApplicationId"] = "adventure-fresh-v2",
            ["KafkaAdventure:Recovery:RestoreTimeout"] = "00:01:00",
            ["KafkaAdventure:RocksDbPath"] = "adventure-test-store"
        });
        builder.AddServiceConfigs(NullLogger.Instance);
        builder.Services.Configure<TopicNamingOptions>(naming =>
        {
            naming.Prefix = "team.";
            naming.Suffix = ".test";
            naming.ReplaceCharacters.Add('-', '_');
            naming.Transform = name => name + "_state";
            naming.Exclude.Add("player-inventories");
        });
        using var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<KafkaOptions>>().Value;

        Assert.True(options.StateRecovery.Enabled);
        Assert.Equal("adventure-fresh-v2", options.StateRecovery.ApplicationId);
        Assert.Equal(options.StateRecovery.ApplicationId, options.CreateConsumerConfig().GroupId);
        Assert.Equal(TimeSpan.FromMinutes(1), options.StateRecovery.RestoreTimeout);
        Assert.Equal("adventure-test-store", app.Services.GetRequiredService<IOptions<RocksDBOptions>>().Value.DataPath);
        Assert.True(options.StartAtStartup);
        Assert.Equal(8, options.StateRecovery.StoreNames.Count);
        string[] stores = [
            "game-commands", "game-locations", "game-world", "game-response",
            "locations", "player-positions", "player-inventories", "player-quests"
        ];
        foreach (var store in stores)
        {
            Assert.Contains(app.MapStream<object, object>(store).TopicName, options.StateRecovery.StoreNames);
        }
        Assert.Contains("team.locations_state.test", options.StateRecovery.StoreNames);
        Assert.Contains("player-inventories", options.StateRecovery.StoreNames);
        Assert.Empty(app.Services.GetRequiredService<StreamTopologyRegistry>().Topologies);
        app.MapCommand();
        app.MapLocations();
        app.MapAdventure();
        app.MapOutput();
        Assert.Equal(
            ["adventure-commands", "adventure-locations", "adventure-output", "adventure-world"],
            app.Services.GetRequiredService<StreamTopologyRegistry>().Topologies.Select(topology => topology.Name).Order());
    }
}
