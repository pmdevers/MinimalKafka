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
            await context.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA IF NOT EXISTS minimal_kafka;
                CREATE TABLE IF NOT EXISTS minimal_kafka.schema_version (
                    id integer PRIMARY KEY CHECK (id = 1),
                    version integer NOT NULL
                );
                INSERT INTO minimal_kafka.schema_version (id, version) VALUES (1, 1)
                    ON CONFLICT (id) DO NOTHING;
                """, cancellationToken).ConfigureAwait(false);

            var version = await context.Database.SqlQueryRaw<int>(
                "SELECT version AS \"Value\" FROM minimal_kafka.schema_version WHERE id = 1")
                .SingleAsync(cancellationToken).ConfigureAwait(false);
            if (version != 1)
            {
                throw new InvalidOperationException($"Unsupported MinimalKafka PostgreSQL schema version: {version}.");
            }

            await context.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS minimal_kafka.streams (
                    store_namespace text NOT NULL,
                    topic text NOT NULL,
                    key bytea NOT NULL,
                    value bytea NOT NULL,
                    PRIMARY KEY (store_namespace, topic, key)
                );
                CREATE TABLE IF NOT EXISTS minimal_kafka.aggregates (
                    store_id text NOT NULL,
                    key bytea NOT NULL,
                    state bytea NOT NULL,
                    offsets bytea NOT NULL,
                    revision bigint NOT NULL,
                    PRIMARY KEY (store_id, key)
                );
                CREATE TABLE IF NOT EXISTS minimal_kafka.outbox (
                    id uuid PRIMARY KEY,
                    store_id text NOT NULL,
                    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
                    message bytea NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_outbox_store_sequence
                    ON minimal_kafka.outbox (store_id, sequence);
                """, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class PostgreSqlInitializationService(PostgreSqlInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => initializer.EnsureInitializedAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
