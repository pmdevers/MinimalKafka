using Examples.Domain;
using Examples.Infrastructure.Storage;
using MinimalKafka.Stream.Aggregate;

namespace Examples.Infrastructure;

public static class InfrastructureExtensions
{
    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddInfrastructure(ILogger logger)
        {
            var services = builder.Services;

            if (builder.Environment.IsDevelopment())
            {
                services.AddSingleton<IAggregateStore<string, User>, InMemoryAggregateStore<string, User>>();
            }
            else
            {

            }

            logger.ServicesRegistered("Infrastructure");

            return builder;
        }
    }
}