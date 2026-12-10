using Examples.Infrastructure.ClaimCheck;
using MinimalKafka;
using MinimalKafka.Dashboard;
using MinimalKafka.Serialization;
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

            services.AddClaimCheckStorage();

            services.AddMinimalKafkaDashboard();

            services.AddMinimalKafka(config =>
            {
                config
                .WithJsonSerializer(configureSerializer: x =>
                {
                    x.Converters.Add(new JsonStringEnumConverter());
                })
                .WithClaimCheck();
            });

            logger.ServicesRegistered("Configuration");

            return builder;
        }
    }
}