using Confluent.Kafka;
using Microsoft.AspNetCore.ResponseCompression;
using MinimalKafka;
using MinimalKafka.Dashboard;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KafkaAdventure.Configuration;

public static class ServiceConfigs
{
    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddServiceConfigs(ILogger logger)
        {
            var services = builder.Services;

            services.AddSignalR();
            services.AddMemoryCache();
            services.AddHealthChecks();
            services.AddResponseCompression(options =>
            {
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                    ["application/octet-stream"]);
            });

            services.AddMinimalKafkaDashboard();
            services.AddMinimalKafka(config =>
            {
                config.WithConfiguration(builder.Configuration.GetSection("Kafka"))
                    .WithTopicNaming(options =>
                    {
                        options.Suffix = $"-{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")?.ToLower()}";
                    })
                    .WithGroupId(AppDomain.CurrentDomain.FriendlyName + "-test")
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithJsonSerializer(configureSerializer: serializerOptions =>
                    {
                        serializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                        serializerOptions.Converters.Add(new JsonStringEnumConverter());
                    })
                    .WithConsumerDurationLogging()
                    .WithRocksDB(options =>
                    {
                        var path = builder.Configuration["KafkaAdventure:RocksDbPath"];
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            options.DataPath = path;
                        }
                    });
            });

            var recovery = builder.Configuration.GetSection("KafkaAdventure:Recovery");
            services.AddOptions<KafkaOptions>().Configure<IServiceProvider>((options, provider) =>
            {
                options.StateRecovery.Enabled = recovery.GetValue<bool>("Enabled");
                if (!options.StateRecovery.Enabled)
                {
                    return;
                }

                options.StateRecovery.ApplicationId = recovery.GetValue<string>("ApplicationId")
                    ?? "KafkaAdventure-recovery-v1";
                ArgumentException.ThrowIfNullOrWhiteSpace(options.StateRecovery.ApplicationId);
                options.Consumer["group.id"] = options.StateRecovery.ApplicationId;
                options.StateRecovery.RestoreTimeout = recovery.GetValue("RestoreTimeout", TimeSpan.FromSeconds(30));

                // Resolve names through the same public stream API used by source and dynamic stores.
                var app = new ApplicationBuilder(provider);
                string[] stores = [
                    "game-commands", "game-locations", "game-world", "game-response",
                    "locations", "player-positions", "player-inventories", "player-quests"
                ];
                options.StateRecovery.StoreNames = stores
                    .Select(store => app.MapStream<object, object>(store).TopicName)
                    .ToHashSet(StringComparer.Ordinal);
            });

            logger.ServicesRegistered("Services");

            return builder;
        }
    }
}
