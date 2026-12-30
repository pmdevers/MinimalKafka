using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Aggregate;
using Npgsql;

namespace MinimalKafka.PostgreSQL.Tests;

public sealed class PostgreSQLOptionsTests
{
    [Fact]
    public void WithPostgreSQL_RegistersStreamAndAggregateStores()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka(builder => builder.WithPostgreSQL(options =>
            options.ConnectionString = "Host=localhost;Database=unused;Username=unused"));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.NotNull(provider.GetRequiredService<IKafkaStoreFactory>());
        Assert.Single(scope.ServiceProvider.GetServices<IAggregateStore<string, State>>());
        Assert.Equal("default", provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.StoreNamespace);
    }

    [Fact]
    public void WithPostgreSQL_UsesOptionsConfiguration()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka(builder => builder.WithPostgreSQL(options =>
            options.ConnectionString = "Host=localhost;Database=initial;Username=unused"));
        services.Configure<PostgreSqlOptions>(options =>
        {
            options.ConnectionString = "Host=localhost;Database=configured;Username=unused";
            options.StoreNamespace = "configured-store";
        });
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var options = provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;

        Assert.Equal("Host=localhost;Database=configured;Username=unused", options.ConnectionString);
        Assert.Equal("configured-store", options.StoreNamespace);
        Assert.NotNull(provider.GetRequiredService<IKafkaStoreFactory>());
        var contextType = services.Single(descriptor => descriptor.ServiceType.Name == "PostgreSqlContext").ServiceType;
        using var scope = provider.CreateScope();
        var context = Assert.IsAssignableFrom<DbContext>(scope.ServiceProvider.GetRequiredService(contextType));
        var connection = new NpgsqlConnectionStringBuilder(context.Database.GetDbConnection().ConnectionString);
        Assert.Equal("configured", connection.Database);
    }

    [Theory]
    [InlineData(null, "default")]
    [InlineData("", "default")]
    [InlineData("  ", "default")]
    [InlineData("Host=localhost", null)]
    [InlineData("Host=localhost", "")]
    [InlineData("Host=localhost", "  ")]
    public async Task WithPostgreSQL_RejectsInvalidOptions(string? connectionString, string? storeNamespace)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka(builder => builder.WithPostgreSQL(options =>
        {
            options.ConnectionString = connectionString!;
            options.StoreNamespace = storeNamespace!;
        }));
        using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(CancellationToken.None));
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IKafkaStoreFactory>());
    }

    public sealed class State
    {
        public int Value { get; set; }
    }
}
