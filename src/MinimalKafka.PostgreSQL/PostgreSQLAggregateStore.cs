using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MinimalKafka.PostgreSQL.Models;
using MinimalKafka.Stream.Aggregate;
using Npgsql;
using System.Text.Json;

namespace MinimalKafka.PostgreSQL;

internal sealed class PostgreSqlAggregateStore<TKey, TState>(
    IDbContextFactory<PostgreSqlContext> contextFactory,
    PostgreSqlInitializer initializer,
    IOptions<PostgreSqlOptions> options) : IAggregateStore<TKey, TState>
    where TKey : notnull
{
    private readonly string _storeId = JsonSerializer.Serialize(new[]
    {
        options.Value.StoreNamespace,
        TypeId(typeof(TKey)),
        TypeId(typeof(TState))
    });

    public async Task<AggregateSnapshot<TState>?> LoadAsync(TKey key, CancellationToken cancellationToken)
    {
        var row = await FindAsync(key, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var offsets = Deserialize<OffsetEntry[]>(row.Offsets)
            .ToDictionary(item => new AggregatePartition(item.Topic, item.Partition), item => item.Offset);
        return new AggregateSnapshot<TState>(Deserialize<TState>(row.State), row.Revision, offsets);
    }

    public async Task CommitAsync(TKey key, AggregateSnapshot<TState> snapshot, long? expectedRevision,
        AggregateOutboxMessage<TKey, TState> output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(output);
        var keyBytes = JsonSerializer.SerializeToUtf8Bytes(key);
        var state = JsonSerializer.SerializeToUtf8Bytes(snapshot.State);
        if (snapshot.Revision != checked((expectedRevision ?? 0) + 1) ||
            output.Revision != snapshot.Revision ||
            !keyBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(output.Key)) ||
            !state.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(output.State)) ||
            !snapshot.Offsets.TryGetValue(output.Source, out var sourceOffset) || sourceOffset != output.Offset)
        {
            throw new ArgumentException("The snapshot and outbox message do not describe the same transition.");
        }

        var offsets = JsonSerializer.SerializeToUtf8Bytes(snapshot.Offsets.Select(
            item => new OffsetEntry(item.Key.Topic, item.Key.Partition, item.Value)).ToArray());
        var message = JsonSerializer.SerializeToUtf8Bytes(output);

        await initializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The input offset advances after this commit, so it must not be acknowledged before it is durable.
        // remote_apply is stronger than on and is kept.
        await context.Database.ExecuteSqlRawAsync(
            "SELECT set_config('synchronous_commit', 'on', true) WHERE current_setting('synchronous_commit') <> 'remote_apply'",
            cancellationToken).ConfigureAwait(false);
        var lockName = "minimal-kafka:commit:" + _storeId;
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockName}, 0))", cancellationToken).ConfigureAwait(false);

        var row = await context.Aggregates.SingleOrDefaultAsync(
            x => x.StoreId == _storeId && x.Key == keyBytes, cancellationToken).ConfigureAwait(false);
        if (row?.Revision != expectedRevision)
        {
            throw new AggregateConcurrencyException("The aggregate was modified concurrently.");
        }

        if (row is null)
        {
            row = new AggregateRow
            {
                StoreId = _storeId,
                Key = keyBytes,
                State = state,
                Offsets = offsets
            };
            context.Aggregates.Add(row);
        }

        row.State = state;
        row.Offsets = offsets;
        row.Revision = snapshot.Revision;
        context.Outbox.Add(new OutboxRow { Id = output.Id, StoreId = _storeId, Message = message });
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> AcquireDispatchLeaseAsync(CancellationToken cancellationToken)
    {
        await initializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var connectionString = new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false
        }.ConnectionString;
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_lock(hashtextextended(@name, 0))", connection);
            command.Parameters.AddWithValue("name", "minimal-kafka:dispatch:" + _storeId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<AggregateOutboxMessage<TKey, TState>?> GetPendingAsync(CancellationToken cancellationToken)
    {
        await initializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await context.Outbox.AsNoTracking().Where(x => x.StoreId == _storeId)
            .OrderBy(x => x.Sequence).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : Deserialize<AggregateOutboxMessage<TKey, TState>>(row.Message);
    }

    public async Task CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await initializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await context.Outbox.Where(x => x.StoreId == _storeId)
            .OrderBy(x => x.Sequence).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || row.Id != id)
        {
            throw new InvalidOperationException("The pending outbox message has changed.");
        }
        context.Outbox.Remove(row);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<AggregateRow?> FindAsync(TKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var keyBytes = JsonSerializer.SerializeToUtf8Bytes(key);
        await initializer.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.Aggregates.AsNoTracking().SingleOrDefaultAsync(
            x => x.StoreId == _storeId && x.Key == keyBytes, cancellationToken).ConfigureAwait(false);
    }

    private static TValue Deserialize<TValue>(byte[] value) =>
        JsonSerializer.Deserialize<TValue>(value)
        ?? throw new InvalidOperationException($"Could not deserialize aggregate value of type '{typeof(TValue)}'.");

    private static string TypeId(Type type)
    {
        if (type.IsArray)
        {
            var suffix = type.IsSZArray ? "[]" : "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsSZArray && type.GetArrayRank() == 1)
            {
                suffix = "[*]";
            }
            return TypeId(type.GetElementType()!) + suffix;
        }
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var name = definition.Assembly.GetName().Name + ":" + definition.FullName;
        return type.IsGenericType ? name + "[" + string.Join(",", type.GetGenericArguments().Select(TypeId)) + "]" : name;
    }

    private sealed record OffsetEntry(string Topic, int Partition, long Offset);
}
