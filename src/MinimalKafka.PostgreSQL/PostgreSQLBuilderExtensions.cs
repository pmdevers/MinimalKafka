using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MinimalKafka.PostgreSQL;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Aggregate;

namespace MinimalKafka;

/// <summary>Registers PostgreSQL-backed stream and aggregate stores.</summary>
public static class PostgreSqlBuilderExtensions
{
    extension(IMinimalKafkaBuilder builder)
    {
        /// <summary>Configures PostgreSQL persistence and automatic schema initialization.</summary>
        /// <param name="configure">Configures the PostgreSQL connection and store namespace.</param>
        /// <returns>The current builder.</returns>
        public IMinimalKafkaBuilder WithPostgreSQL(Action<PostgreSqlOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configure);
            var services = builder.Services;
            if (services.Any(descriptor => descriptor.ServiceType == typeof(PostgreSqlInitializer)))
            {
                throw new InvalidOperationException("PostgreSQL storage is already configured.");
            }

            services.AddOptions<PostgreSqlOptions>()
                .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString), "A PostgreSQL connection string is required.")
                .Validate(options => !string.IsNullOrWhiteSpace(options.StoreNamespace), "A PostgreSQL store namespace is required.")
                .ValidateOnStart();
            services.Configure(configure);
            services.AddSingleton(provider =>
            {
                var options = provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;
                return new PostgreSqlConnectionOptions(options.ConnectionString, options.StoreNamespace);
            });
            services.AddDbContextFactory<PostgreSqlContext>((provider, options) =>
                options.UseNpgsql(provider.GetRequiredService<PostgreSqlConnectionOptions>().ConnectionString));
            services.AddSingleton<PostgreSqlInitializer>();
            services.AddHostedService<PostgreSqlInitializationService>();
            services.Replace(ServiceDescriptor.Singleton<IKafkaStoreFactory, PostgreSqlStreamStoreFactory>());
            services.Replace(ServiceDescriptor.Scoped(typeof(IAggregateStore<,>), typeof(PostgreSqlAggregateStore<,>)));
            return builder;
        }
    }
}

internal sealed record PostgreSqlConnectionOptions(string ConnectionString, string StoreNamespace);
