using Microsoft.Extensions.Options;
using Npgsql;
using System.Collections.Concurrent;

namespace MinimalKafka.PostgreSQL;

/// <summary>Holds one dedicated connection per aggregate store for its dispatch lease.</summary>
internal sealed class PostgreSqlDispatchLeases(IOptions<PostgreSqlOptions> options) : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    public async Task<IAsyncDisposable> AcquireAsync(string storeId, CancellationToken cancellationToken)
    {
        var slot = _slots.GetOrAdd(storeId, static id => new Slot("minimal-kafka:dispatch:" + id));
        // Session advisory locks are reentrant, so the shared connection needs its own in-process exclusion.
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slot.Connection is not null)
            {
                try
                {
                    await LockAsync(slot, cancellationToken).ConfigureAwait(false);
                    return new Lease(slot);
                }
                catch (NpgsqlException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The idle connection was lost; try once more with a new one.
                }
            }

            await LockAsync(slot, cancellationToken).ConfigureAwait(false);
            return new Lease(slot);
        }
        catch
        {
            slot.Gate.Release();
            throw;
        }
    }

    private async Task LockAsync(Slot slot, CancellationToken cancellationToken)
    {
        try
        {
            if (slot.Connection is null)
            {
                var connectionString = new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
                {
                    Pooling = false,
                    Multiplexing = false,
                    Enlist = false
                }.ConnectionString;
                slot.Connection = new NpgsqlConnection(connectionString);
                await slot.Connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_lock(hashtextextended(@name, 0))", slot.Connection);
            // A standby waits here for as long as another instance holds the lease; cancellation ends the wait.
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("name", slot.Name);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Closing the session also releases a lock that may have been granted.
            await slot.DiscardAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var slot in _slots.Values)
        {
            await slot.DiscardAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
        {
            slot.Connection?.Dispose();
            slot.Connection = null;
        }
    }

    private sealed class Slot(string name)
    {
        public string Name { get; } = name;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public NpgsqlConnection? Connection { get; set; }

        public async ValueTask DiscardAsync()
        {
            var connection = Connection;
            Connection = null;
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class Lease(Slot slot) : IAsyncDisposable
    {
        private Slot? _slot = slot;

        public async ValueTask DisposeAsync()
        {
            var held = Interlocked.Exchange(ref _slot, null);
            if (held is null)
            {
                return;
            }

            try
            {
                if (held.Connection is { } connection)
                {
                    await using var command = new NpgsqlCommand(
                        "SELECT pg_advisory_unlock(hashtextextended(@name, 0))", connection);
                    command.Parameters.AddWithValue("name", held.Name);
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
            {
                // Closing the session releases the lock, without hiding a failure of the dispatch itself.
                await held.DiscardAsync().ConfigureAwait(false);
            }
            finally
            {
                held.Gate.Release();
            }
        }
    }
}
