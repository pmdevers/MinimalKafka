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
                services.AddSingleton<InMemoryAggregateStore<Guid, User>>();
                services.AddSingleton<IAggregateStore<Guid, User>>(sp => sp.GetRequiredService<InMemoryAggregateStore<Guid, User>>());
            }
            else
            {

            }

            logger.ServicesRegistered("Infrastructure");

            return builder;
        }
    }
}