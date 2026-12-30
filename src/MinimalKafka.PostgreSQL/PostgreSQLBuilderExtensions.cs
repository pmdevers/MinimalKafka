using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        /// <param name="connectionString">The PostgreSQL connection string.</param>
        /// <param name="storeNamespace">Separates stores belonging to different applications in the same database.</param>
        /// <returns>The current builder.</returns>
        public IMinimalKafkaBuilder WithPostgreSQL(string connectionString, string storeNamespace = "default")
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            ArgumentException.ThrowIfNullOrWhiteSpace(storeNamespace);
            var services = builder.Services;
            if (services.Any(descriptor => descriptor.ServiceType == typeof(PostgreSqlInitializer)))
            {
                throw new InvalidOperationException("PostgreSQL storage is already configured.");
            }

            services.AddDbContextFactory<PostgreSqlContext>(options => options.UseNpgsql(connectionString));
            services.AddSingleton(new PostgreSqlConnectionOptions(connectionString, storeNamespace));
            services.AddSingleton<PostgreSqlInitializer>();
            services.AddHostedService<PostgreSqlInitializationService>();
            services.Replace(ServiceDescriptor.Singleton<IKafkaStoreFactory, PostgreSqlStreamStoreFactory>());
            services.Replace(ServiceDescriptor.Scoped(typeof(IAggregateStore<,>), typeof(PostgreSqlAggregateStore<,>)));
            return builder;
        }
    }
}

internal sealed record PostgreSqlConnectionOptions(string ConnectionString, string StoreNamespace);
