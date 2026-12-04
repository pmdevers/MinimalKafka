using Confluent.Kafka;
using Examples.Domain;
using Examples.Infrastructure.ClaimCheck;
using MinimalKafka;
using MinimalKafka.Dashboard;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;
using System.Text.Json.Serialization;

namespace Examples.Configuration;

public static class ServiceConfigs
{
    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddServiceConfigs(ILogger logger)
        {
            var services = builder.Services;

            services.AddOptions();
            services.AddOpenApi();
            services.AddHealthChecks();
            services.AddAntiforgery();
            services.AddValidation();

            services.AddClaimCheckStorage(builder.Configuration);

            services.AddMinimalKafkaDashboard();

            services.AddMinimalKafka(config =>
            {
                config
                .WithConfiguration(builder.Configuration.GetSection("Kafka"))
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithJsonSerializer(configureSerializer: x =>
                {
                    x.Converters.Add(new JsonStringEnumConverter());
                })
                .WithClaimCheck();
            });

            services.AddSingleton<IAggregateProjector<User>, UserProjector>();

            logger.ServicesRegistered("Configuration");

            return builder;
        }
    }
}