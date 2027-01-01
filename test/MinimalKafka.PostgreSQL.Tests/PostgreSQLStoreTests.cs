using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Producing;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Aggregate;
using Npgsql;
using System.Text;
using System.Text.Json;

namespace MinimalKafka.PostgreSQL.Tests;

public sealed class PostgreSQLStoreTests(PostgreSqlContainerFixture container) : IClassFixture<PostgreSqlContainerFixture>
{
    [Fact]
    public async Task TaskStores_RestoreAndRemainIsolatedAcrossProviders()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        await using var otherNamespace = test.CreateProvider(test.StoreNamespace + "-other");
        var factory = test.Provider.GetRequiredService<IKafkaStoreFactory>();
        var id = new StreamTaskId("topology", 0);
        var store = factory.GetStore("store", id);
        byte[] key = [0, 255];
        await store.AddOrUpdate(key, "old"u8.ToArray());
        await store.RestoreUpsertAsync(key, "restored"u8.ToArray());
        await store.RestoreUpsertAsync("empty"u8.ToArray(), Array.Empty<byte>());
        await factory.GetStore("store", new StreamTaskId("topology", 1)).AddOrUpdate(key, "partition"u8.ToArray());
        await factory.GetStore("store", new StreamTaskId("other", 0)).AddOrUpdate(key, "topology"u8.ToArray());
        await factory.GetStore("other", id).AddOrUpdate(key, "store"u8.ToArray());
        await factory.GetStore("store").AddOrUpdate(key, "legacy"u8.ToArray());
        await otherNamespace.GetRequiredService<IKafkaStoreFactory>().GetStore("store", id).AddOrUpdate(key, "namespace"u8.ToArray());
        Assert.Throws<ArgumentNullException>(() => factory.GetStore("store", default));

        await using var restarted = test.CreateProvider(test.StoreNamespace);
        var reopened = restarted.GetRequiredService<IKafkaStoreFactory>();
        var restored = reopened.GetStore("store", id);
        Assert.Equal(id, restored.TaskId);
        Assert.Equal("store", restored.StoreName);
        Assert.Equal("restored"u8.ToArray(), await restored.FindByKeyAsync(key));
        Assert.Empty((await restored.FindByKeyAsync("empty"u8.ToArray()))!);
        await restored.RestoreDeleteAsync(key);
        await restored.RestoreDeleteAsync(key);
        Assert.Null(await restored.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("topology", 1)).FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("other", 0)).FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await reopened.GetStore("other", id).FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await reopened.GetStore("store").FindByKeyAsync(key));
        Assert.Equal("namespace"u8.ToArray(), await otherNamespace.GetRequiredService<IKafkaStoreFactory>().GetStore("store", id).FindByKeyAsync(key));
        var items = new List<byte[]>();
        await foreach (var item in restored.GetItems()) items.Add(item);
        Assert.Empty(Assert.Single(items));

        await restored.AddOrUpdate(key, "stale"u8.ToArray());
        await restored.AddOrUpdate(Array.Empty<byte>(), "empty-key"u8.ToArray());
        await restored.ClearAsync();
        await restored.ClearAsync();
        await using var afterClear = test.CreateProvider(test.StoreNamespace);
        var cleared = afterClear.GetRequiredService<IKafkaStoreFactory>().GetStore("store", id);
        Assert.Null(await cleared.FindByKeyAsync(key));
        Assert.Null(await cleared.FindByKeyAsync(Array.Empty<byte>()));
        Assert.Null(await cleared.FindByKeyAsync("empty"u8.ToArray()));
        items.Clear();
        await foreach (var item in cleared.GetItems()) items.Add(item);
        Assert.Empty(items);
        await cleared.RestoreUpsertAsync(key, "replayed"u8.ToArray());
        Assert.Equal("replayed"u8.ToArray(), await restored.FindByKeyAsync(key));
        Assert.Equal("partition"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("topology", 1)).FindByKeyAsync(key));
        Assert.Equal("topology"u8.ToArray(), await reopened.GetStore("store", new StreamTaskId("other", 0)).FindByKeyAsync(key));
        Assert.Equal("store"u8.ToArray(), await reopened.GetStore("other", id).FindByKeyAsync(key));
        Assert.Equal("legacy"u8.ToArray(), await reopened.GetStore("store").FindByKeyAsync(key));
        Assert.Equal("namespace"u8.ToArray(), await otherNamespace.GetRequiredService<IKafkaStoreFactory>().GetStore("store", id).FindByKeyAsync(key));
    }

    [Fact]
    public async Task TestDatabase_UsesDurableWriteSettings()
    {
        await using var connection = new NpgsqlConnection(container.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT current_setting('fsync'), current_setting('full_page_writes'), current_setting('synchronous_commit')", connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("on", reader.GetString(0));
        Assert.Equal("on", reader.GetString(1));
        Assert.Equal("on", reader.GetString(2));
    }

    [Fact]
    public async Task StartupAndStreamStore_InitializeAndIsolateTopicsAndNamespaces()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        await using var other = test.CreateProvider(test.StoreNamespace + "-other");
        await Task.WhenAll(
            DatabaseFixture.StartInitializerAsync(test.Provider),
            DatabaseFixture.StartInitializerAsync(other));
        var store = test.Provider.GetRequiredService<IKafkaStoreFactory>().GetStore("orders");
        var otherTopic = test.Provider.GetRequiredService<IKafkaStoreFactory>().GetStore("other");
        var otherNamespace = other.GetRequiredService<IKafkaStoreFactory>().GetStore("orders");
        var key = "key"u8.ToArray();

        await store.AddOrUpdate(key, "first"u8.ToArray());
        await store.AddOrUpdate(key, "second"u8.ToArray());
        await otherTopic.AddOrUpdate(key, "other-topic"u8.ToArray());
        await otherNamespace.AddOrUpdate(key, "other-namespace"u8.ToArray());

        Assert.Equal("second", Encoding.UTF8.GetString((await store.FindByKeyAsync(key))!));
        await store.RemoveAsync(key);
        Assert.Null(await store.FindByKeyAsync(key));
        Assert.Equal("other-topic", Encoding.UTF8.GetString((await otherTopic.FindByKeyAsync(key))!));
        Assert.Equal("other-namespace", Encoding.UTF8.GetString((await otherNamespace.FindByKeyAsync(key))!));
        var items = new List<byte[]>();
        await foreach (var item in store.GetItems())
        {
            items.Add(item);
        }
        Assert.Single(items);
        Assert.Equal("second", Encoding.UTF8.GetString(items[0]));
    }

    [Fact]
    public async Task AggregateStore_CommitsSynchronouslyWhenSessionDefaultIsOff()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(container.ConnectionString)
        {
            Options = "-c synchronous_commit=off"
        }.ConnectionString;
        await using var test = await DatabaseFixture.CreateAsync(connectionString);
        var trigger = "require_sync_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(container.ConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"""
            CREATE FUNCTION minimal_kafka.{trigger}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF current_setting('synchronous_commit') <> 'on' THEN
                    RAISE EXCEPTION 'synchronous_commit is off';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER {trigger} BEFORE INSERT ON minimal_kafka.outbox FOR EACH ROW
                WHEN (strpos(NEW.store_id, '{test.StoreNamespace}') > 0)
                EXECUTE FUNCTION minimal_kafka.{trigger}();
            """, connection);
        await create.ExecuteNonQueryAsync();
        try
        {
            using var scope = test.Provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
            var (snapshot, output) = Transition(1, 5);

            await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);

            Assert.Equal(output.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        }
        finally
        {
            await using var drop = new NpgsqlCommand(
                $"DROP TRIGGER {trigger} ON minimal_kafka.outbox; DROP FUNCTION minimal_kafka.{trigger}();", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task AggregateStore_DispatchLeaseWaitsBeyondTheCommandTimeout()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(container.ConnectionString)
        {
            CommandTimeout = 1
        }.ConnectionString;
        await using var test = await DatabaseFixture.CreateAsync(connectionString);
        await using var other = test.CreateProvider(test.StoreNamespace);
        using var scope = test.Provider.CreateScope();
        using var otherScope = other.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var otherStore = otherScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var holder = await store.AcquireDispatchLeaseAsync(timeout.Token);
        var standby = otherStore.AcquireDispatchLeaseAsync(timeout.Token);
        await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
        Assert.False(standby.IsCompleted);

        await holder.DisposeAsync();
        await using var lease = await standby;
    }

    [Fact]
    public async Task AggregateStore_DispatchLeaseReusesAndReplacesItsConnection()
    {
        var applicationName = "lease-" + Guid.NewGuid().ToString("N");
        var connectionString = new NpgsqlConnectionStringBuilder(container.ConnectionString)
        {
            ApplicationName = applicationName
        }.ConnectionString;
        await using var test = await DatabaseFixture.CreateAsync(connectionString);
        using var scope = test.Provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        await using var admin = new NpgsqlConnection(container.ConnectionString);
        await admin.OpenAsync();

        async Task<List<int>> LeaseSessions()
        {
            await using var command = new NpgsqlCommand(
                "SELECT pid FROM pg_stat_activity WHERE application_name = @name AND query LIKE '%pg_advisory_unlock%'", admin);
            command.Parameters.AddWithValue("name", applicationName);
            await using var reader = await command.ExecuteReaderAsync();
            var sessions = new List<int>();
            while (await reader.ReadAsync())
            {
                sessions.Add(reader.GetInt32(0));
            }
            return sessions;
        }

        await (await store.AcquireDispatchLeaseAsync(CancellationToken.None)).DisposeAsync();
        var session = Assert.Single(await LeaseSessions());
        await (await store.AcquireDispatchLeaseAsync(CancellationToken.None)).DisposeAsync();
        Assert.Equal(session, Assert.Single(await LeaseSessions()));

        await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(@pid, 5000)", admin);
        terminate.Parameters.AddWithValue("pid", session);
        await terminate.ExecuteNonQueryAsync();
        await (await store.AcquireDispatchLeaseAsync(CancellationToken.None)).DisposeAsync();
        Assert.NotEqual(session, Assert.Single(await LeaseSessions()));
    }

    [Fact]
    public async Task AggregateStore_PersistsIsolatedSnapshotAndOutboxAcrossProviders()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        using var scope = test.Provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (snapshot, output) = Transition(1, 5);

        await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);
        var first = await store.LoadAsync("key", CancellationToken.None);
        first!.State.Value = 99;

        await using var restarted = test.CreateProvider(test.StoreNamespace);
        using var restartedScope = restarted.CreateScope();
        var recovered = restartedScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var loaded = await recovered.LoadAsync("key", CancellationToken.None);
        Assert.Equal(1, loaded!.State.Value);
        Assert.Equal(5, loaded.Offsets[new AggregatePartition("events", 0)]);
        Assert.Equal(output.Id, (await recovered.GetPendingAsync(CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task AggregateStore_ConflictAndOutboxFailureDoNotWriteState()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        using var scope = test.Provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (first, output) = Transition(1, 5);
        await store.CommitAsync("key", first, null, output, CancellationToken.None);
        var (second, next) = Transition(2, 6);

        await Assert.ThrowsAsync<AggregateConcurrencyException>(() =>
            store.CommitAsync("key", first, null, output with { Id = Guid.NewGuid() }, CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CommitAsync("key", second, 1, next with { Id = output.Id }, CancellationToken.None));

        Assert.Equal(1, (await store.LoadAsync("key", CancellationToken.None))!.Revision);
        Assert.Equal(output.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        await store.CompleteAsync(output.Id, CancellationToken.None);
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AggregateStore_ConcurrentWritersHaveOneWinner()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        using var firstScope = test.Provider.CreateScope();
        using var secondScope = test.Provider.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var second = secondScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (snapshot, output) = Transition(1, 5);

        async Task<bool> TryCommit(IAggregateStore<string, State> store)
        {
            try
            {
                await store.CommitAsync("key", snapshot, null, output with { Id = Guid.NewGuid() }, CancellationToken.None);
                return true;
            }
            catch (AggregateConcurrencyException)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(TryCommit(first), TryCommit(second));
        Assert.Single(results, value => value);
        Assert.Equal(1, (await first.LoadAsync("key", CancellationToken.None))!.Revision);
        var pending = await first.GetPendingAsync(CancellationToken.None);
        Assert.NotNull(pending);
        await first.CompleteAsync(pending.Id, CancellationToken.None);
        Assert.Null(await first.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AggregateStore_DispatchLeaseExcludesOtherConnections()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        await using var other = test.CreateProvider(test.StoreNamespace);
        using var firstScope = test.Provider.CreateScope();
        using var secondScope = other.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var second = secondScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();

        await using (await first.AcquireDispatchLeaseAsync(CancellationToken.None))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.AcquireDispatchLeaseAsync(timeout.Token));
        }

        using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var secondLease = await second.AcquireDispatchLeaseAsync(retryTimeout.Token);
    }

    [Fact]
    public async Task AggregateProcessor_EnqueuesAndHostedDispatcherPublishes()
    {
        await using var test = await DatabaseFixture.CreateAsync(container.ConnectionString);
        using var scope = test.Provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var producer = test.Provider.GetRequiredService<IKafkaProducer>();
        var published = new TaskCompletionSource<KafkaHeaders>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", Arg.Any<State>(), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                published.TrySetResult(call.Arg<KafkaHeaders>());
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        var context = new KafkaContext(new ConsumeResult<byte[], byte[]>
        {
            Topic = "events",
            Partition = new Partition(0),
            Offset = new Offset(5),
            Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = [], Headers = [] }
        }, producer, scope.ServiceProvider, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, "increment");
        var processor = new AggregateProcessor<string, State>(store, new StateProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        await processor.ProcessAsync(context, "key", CancellationToken.None);
        var pending = await store.GetPendingAsync(CancellationToken.None);
        Assert.NotNull(pending);

        var app = Substitute.For<IApplicationBuilder>();
        app.ApplicationServices.Returns(test.Provider);
        app.MapProjector<string, State, StateProjector>(options =>
        {
            options.EventsTopic = "events";
            options.StateTopic = "state";
            options.ErrorTopic = "errors";
        });
        var dispatcher = test.Provider.GetServices<IHostedService>()
            .Single(service => service.GetType().Name == "AggregateOutboxDispatcher");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await dispatcher.StartAsync(timeout.Token);
            var headers = await published.Task.WaitAsync(timeout.Token);
            Assert.Equal(pending.Id.ToString("D"), headers.Get("x-aggregate-outbox-id"));
            Assert.Equal("1", headers.Get("x-aggregate-revision"));
            while (await store.GetPendingAsync(timeout.Token) is not null)
            {
                await Task.Delay(20, timeout.Token);
            }
            Assert.Equal(1, (await store.LoadAsync("key", timeout.Token))!.State.Value);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private static (AggregateSnapshot<State> Snapshot, AggregateOutboxMessage<string, State> Output) Transition(long revision, long offset)
    {
        var source = new AggregatePartition("events", 0);
        var state = new State { Value = (int)revision };
        return (new AggregateSnapshot<State>(state, revision, new Dictionary<AggregatePartition, long> { [source] = offset }),
            new AggregateOutboxMessage<string, State>(Guid.NewGuid(), "state", "key", state, revision, "trace", source, offset));
    }

    public sealed class State
    {
        public int Value { get; set; }
    }

    private sealed class StateProjector : IAggregateProjector<string, State>
    {
        public Task<ApplyResults<State>> ApplyAsync(KafkaContext context, string key, State? current, CancellationToken cancellationToken) =>
            Task.FromResult(ApplyResults<State>.Ok(new State { Value = (current?.Value ?? 0) + 1 }));
    }

    private sealed class DatabaseFixture(string connectionString, string storeNamespace, ServiceProvider provider) : IAsyncDisposable
    {
        public string StoreNamespace { get; } = storeNamespace;
        public ServiceProvider Provider { get; } = provider;

        public static async Task<DatabaseFixture> CreateAsync(string connectionString)
        {
            var storeNamespace = "test-" + Guid.NewGuid().ToString("N");
            var fixture = new DatabaseFixture(connectionString, storeNamespace, CreateProvider(connectionString, storeNamespace));
            await StartInitializerAsync(fixture.Provider);
            return fixture;
        }

        public ServiceProvider CreateProvider(string storeNamespace) => CreateProvider(connectionString, storeNamespace);

        private static ServiceProvider CreateProvider(string connectionString, string storeNamespace)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddMinimalKafka(builder => builder.WithPostgreSQL(options =>
            {
                options.ConnectionString = connectionString;
                options.StoreNamespace = storeNamespace;
            }));
            services.AddSingleton<IKafkaProducer>(Substitute.For<IKafkaProducer>());
            services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public static Task StartInitializerAsync(IServiceProvider provider) =>
            provider.GetServices<IHostedService>().Single(service => service.GetType().Name == "PostgreSqlInitializationService")
                .StartAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                DELETE FROM minimal_kafka.outbox WHERE store_id LIKE @prefix;
                DELETE FROM minimal_kafka.aggregates WHERE store_id LIKE @prefix;
                DELETE FROM minimal_kafka.streams WHERE store_namespace = @namespace OR store_namespace = @other;
                DELETE FROM minimal_kafka.task_streams WHERE store_namespace = @namespace OR store_namespace = @other;
                """, connection);
            command.Parameters.AddWithValue("prefix", "[" + JsonSerializer.Serialize(StoreNamespace) + ",%");
            command.Parameters.AddWithValue("namespace", StoreNamespace);
            command.Parameters.AddWithValue("other", StoreNamespace + "-other");
            await command.ExecuteNonQueryAsync();
        }
    }
}
