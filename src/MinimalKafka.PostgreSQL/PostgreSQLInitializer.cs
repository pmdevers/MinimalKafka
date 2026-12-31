using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace MinimalKafka.PostgreSQL;

internal sealed class PostgreSqlInitializer(IDbContextFactory<PostgreSqlContext> contextFactory)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1296782411, 1)", cancellationToken).ConfigureAwait(false);
            await context.Database.ExecuteSqlRawAsync(ReadScript("CreateSchema.sql"), cancellationToken).ConfigureAwait(false);

            var version = await context.Database.SqlQueryRaw<int>(
                "SELECT version AS \"Value\" FROM minimal_kafka.schema_version WHERE id = 1")
                .SingleAsync(cancellationToken).ConfigureAwait(false);
            if (version != 1)
            {
                throw new InvalidOperationException($"Unsupported MinimalKafka PostgreSQL schema version: {version}.");
            }

            await context.Database.ExecuteSqlRawAsync(ReadScript("CreateTables.sql"), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ReadScript(string name)
    {
        using var stream = typeof(PostgreSqlInitializer).Assembly
            .GetManifestResourceStream(typeof(PostgreSqlInitializer), $"Scripts.{name}")
            ?? throw new InvalidOperationException($"Embedded SQL script '{name}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed class PostgreSqlInitializationService(PostgreSqlInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.EnsureInitializedAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
