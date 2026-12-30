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

public sealed class PostgreSQLStoreTests
{
    [Fact]
    public void WithPostgreSQL_RegistersStreamAndAggregateStores()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka(builder => builder.WithPostgreSQL("Host=localhost;Database=unused;Username=unused"));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.NotNull(provider.GetRequiredService<IKafkaStoreFactory>());
        Assert.Single(scope.ServiceProvider.GetServices<IAggregateStore<string, State>>());
    }

    [PostgreSqlFact]
    public async Task StartupAndStreamStore_InitializeAndIsolateTopicsAndNamespaces()
    {
        await using var test = await DatabaseFixture.CreateAsync();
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

        Assert.Equal("second", Encoding.UTF8.GetString((await store.FindByKeyAsync(key))!));
        Assert.Null(await otherTopic.FindByKeyAsync(key));
        Assert.Null(await otherNamespace.FindByKeyAsync(key));
        var items = new List<byte[]>();
        await foreach (var item in store.GetItems())
        {
            items.Add(item);
        }
        Assert.Single(items);
        Assert.Equal("second", Encoding.UTF8.GetString(items[0]));
    }

    [PostgreSqlFact]
    public async Task AggregateStore_PersistsIsolatedSnapshotAndOutboxAcrossProviders()
    {
        await using var test = await DatabaseFixture.CreateAsync();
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

    [PostgreSqlFact]
    public async Task AggregateStore_ConflictAndOutboxFailureDoNotWriteState()
    {
        await using var test = await DatabaseFixture.CreateAsync();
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

    [PostgreSqlFact]
    public async Task AggregateStore_ConcurrentWritersHaveOneWinner()
    {
        await using var test = await DatabaseFixture.CreateAsync();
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

    [PostgreSqlFact]
    public async Task AggregateStore_DispatchLeaseExcludesOtherConnections()
    {
        await using var test = await DatabaseFixture.CreateAsync();
        using var firstScope = test.Provider.CreateScope();
        using var secondScope = test.Provider.CreateScope();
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

    [PostgreSqlFact]
    public async Task AggregateProcessor_EnqueuesAndHostedDispatcherPublishes()
    {
        await using var test = await DatabaseFixture.CreateAsync();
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

        public static async Task<DatabaseFixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable(PostgreSqlFactAttribute.ConnectionVariable)!;
            var storeNamespace = "test-" + Guid.NewGuid().ToString("N");
            var fixture = new DatabaseFixture(connectionString, storeNamespace, CreateProvider(connectionString, storeNamespace));
            await StartInitializerAsync(fixture.Provider);
            return fixture;
        }

        public ServiceProvider CreateProvider(string storeNamespace) => CreateProvider(connectionString, storeNamespace);

        private static ServiceProvider CreateProvider(string connectionString, string storeNamespace)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddMinimalKafka(builder => builder.WithPostgreSQL(connectionString, storeNamespace));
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
                """, connection);
            command.Parameters.AddWithValue("prefix", "[" + JsonSerializer.Serialize(StoreNamespace) + ",%");
            command.Parameters.AddWithValue("namespace", StoreNamespace);
            command.Parameters.AddWithValue("other", StoreNamespace + "-other");
            await command.ExecuteNonQueryAsync();
        }
    }
}

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public const string ConnectionVariable = "MINIMAL_KAFKA_POSTGRES_TEST_CONNECTION";

    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
        {
            Skip = $"Set {ConnectionVariable} to run PostgreSQL integration tests.";
        }
    }
}
