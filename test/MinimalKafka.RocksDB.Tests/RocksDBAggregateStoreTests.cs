using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Producing;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Aggregate;
using MinimalKafka.Stream.Storage.RocksDB;
using RocksDbSharp;

namespace MinimalKafka.RocksDB.Tests;

public sealed class RocksDBAggregateStoreTests
{
    [Fact]
    public async Task RegistrationAndRestart_PreserveIsolatedSnapshotsAndPendingOutput()
    {
        using var fixture = new StoreFixture();
        var (snapshot, output) = Transition("key", 1, 5);
        output = output with
        {
            Payload = new AggregateOutboxPayload([1, 2], "Summary", new Dictionary<string, byte[]?> { ["schema"] = [3] })
        };
        using (var provider = fixture.CreateProvider())
        {
            var factory = Assert.IsType<RocksDBStreamStoreFactory>(provider.GetRequiredService<IKafkaStoreFactory>());
            var stream = factory.GetStore("events", new StreamTaskId("topology", 0));
            await stream.AddOrUpdate("key"u8.ToArray(), "stream"u8.ToArray());
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
            Assert.Equal("RocksDBAggregateStore`2", store.GetType().Name);
            await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);
            Assert.Equal("stream"u8.ToArray(), await stream.FindByKeyAsync("key"u8.ToArray()));
            snapshot.State.Value = 99;
            var loaded = await store.LoadAsync("key", CancellationToken.None);
            loaded!.State.Value = 42;
            var pending = await store.GetPendingAsync(CancellationToken.None);
            pending!.State.Value = 88;
        }

        using var restarted = fixture.CreateProvider();
        using var restartedScope = restarted.CreateScope();
        var recovered = restartedScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var restored = await recovered.LoadAsync("key", CancellationToken.None);
        Assert.Equal(1, restored!.State.Value);
        Assert.Equal(5, restored.Offsets[new AggregatePartition("events", 0)]);
        Assert.Equal(output.Id, (await recovered.GetPendingAsync(CancellationToken.None))!.Id);
        Assert.Equal(1, (await recovered.GetPendingAsync(CancellationToken.None))!.State.Value);
        var payload = (await recovered.GetPendingAsync(CancellationToken.None))!.Payload!;
        Assert.Equal([1, 2], payload.Value);
        Assert.Equal("Summary", payload.EventType);
        Assert.Equal([3], payload.Headers!["schema"]);
        var (nextSnapshot, nextOutput) = Transition("key", 2, 6);
        await recovered.CommitAsync("key", nextSnapshot, 1, nextOutput, CancellationToken.None);
        await recovered.CompleteAsync(output.Id, CancellationToken.None);
        Assert.Equal(nextOutput.Id, (await recovered.GetPendingAsync(CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task ConcurrentFirstInserts_HaveOneWinnerAndOnePendingMessage()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var scope1 = provider.CreateScope();
        using var scope2 = provider.CreateScope();
        var first = scope1.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var second = scope2.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (snapshot, output) = Transition("key", 1, 5);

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

        var results = await Task.WhenAll(Task.Run(() => TryCommit(first)), Task.Run(() => TryCommit(second)));
        Assert.Single(results, value => value);
        Assert.Equal(1, (await first.LoadAsync("key", CancellationToken.None))!.Revision);
        var pending = await first.GetPendingAsync(CancellationToken.None);
        Assert.NotNull(pending);
        await first.CompleteAsync(pending.Id, CancellationToken.None);
        Assert.Null(await first.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConflictsAndDuplicateIds_DoNotChangeStateOrOutbox()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (first, output) = Transition("key", 1, 5);
        var (second, next) = Transition("key", 2, 6);
        await store.CommitAsync("key", first, null, output, CancellationToken.None);

        await Assert.ThrowsAsync<AggregateConcurrencyException>(() =>
            store.CommitAsync("key", first, null, output with { Id = Guid.NewGuid() }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CommitAsync("key", second, 1, next with { Id = output.Id }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CommitAsync("key", second, 1, next with { Offset = 7 }, CancellationToken.None));

        Assert.Equal(1, (await store.LoadAsync("key", CancellationToken.None))!.Revision);
        Assert.Equal(output.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        await store.CommitAsync("key", second, 1, next, CancellationToken.None);
        await Assert.ThrowsAsync<AggregateConcurrencyException>(() =>
            store.CommitAsync("key", second, 1, next with { Id = Guid.NewGuid() }, CancellationToken.None));
        await store.CompleteAsync(output.Id, CancellationToken.None);
        Assert.Equal(next.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        await store.CompleteAsync(next.Id, CancellationToken.None);
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Outbox_PreservesCommitOrderAcrossKeysAndRejectsWrongAcknowledgement()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (first, output1) = Transition("first", 1, 5);
        var (second, output2) = Transition("second", 1, 6);
        await store.CommitAsync("first", first, null, output1, CancellationToken.None);
        await store.CommitAsync("second", second, null, output2, CancellationToken.None);

        Assert.Equal(output1.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAsync(output2.Id, CancellationToken.None));
        await store.CompleteAsync(output1.Id, CancellationToken.None);
        Assert.Equal(output2.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
        await store.CompleteAsync(output2.Id, CancellationToken.None);
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FieldBasedKeys_DoNotShareAnAggregate()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<(string, int), State>>();
        var source = new AggregatePartition("events", 0);
        var state = new State { Value = 1 };
        var snapshot = new AggregateSnapshot<State>(state, 1, new Dictionary<AggregatePartition, long> { [source] = 5 });

        await store.CommitAsync(("tenant", 1), snapshot, null,
            new(Guid.NewGuid(), "state", ("tenant", 1), state, 1, null, source, 5), CancellationToken.None);

        Assert.Null(await store.LoadAsync(("tenant", 2), CancellationToken.None));
        Assert.Equal(("tenant", 1), (await store.GetPendingAsync(CancellationToken.None))!.Key);
    }

    [Fact]
    public async Task Outbox_FindsNewOutputAfterBeingDrained()
    {
        using var fixture = new StoreFixture();
        var (first, output1) = Transition("first", 1, 5);
        var (second, output2) = Transition("second", 1, 6);
        var (third, output3) = Transition("third", 1, 7);
        using (var provider = fixture.CreateProvider())
        {
            using var scope = provider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
            Assert.Null(await store.GetPendingAsync(CancellationToken.None));
            await store.CommitAsync("first", first, null, output1, CancellationToken.None);
            Assert.Equal(output1.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
            await store.CompleteAsync(output1.Id, CancellationToken.None);
            Assert.Null(await store.GetPendingAsync(CancellationToken.None));
            await store.CommitAsync("second", second, null, output2, CancellationToken.None);
            Assert.Equal(output2.Id, (await store.GetPendingAsync(CancellationToken.None))!.Id);
            await store.CompleteAsync(output2.Id, CancellationToken.None);
        }

        using var restarted = fixture.CreateProvider();
        using var restartedScope = restarted.CreateScope();
        var recovered = restartedScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        Assert.Null(await recovered.GetPendingAsync(CancellationToken.None));
        await recovered.CommitAsync("third", third, null, output3, CancellationToken.None);
        Assert.Equal(output3.Id, (await recovered.GetPendingAsync(CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task DispatchLease_IsSharedAcrossScopesAndSupportsCancellation()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var second = secondScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();

        await using (await first.AcquireDispatchLeaseAsync(CancellationToken.None))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.AcquireDispatchLeaseAsync(timeout.Token));
        }

        using var retry = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var lease = await second.AcquireDispatchLeaseAsync(retry.Token);
    }

    [Fact]
    public async Task SeparateAggregateTypes_AreIsolated()
    {
        using var fixture = new StoreFixture();
        using var provider = fixture.CreateProvider();
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var other = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, OtherState>>();
        var (snapshot, output) = Transition("key", 1, 5);
        await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);
        var stream = provider.GetRequiredService<IKafkaStoreFactory>().GetStore("events", new StreamTaskId("topology", 0));
        await stream.AddOrUpdate("key"u8.ToArray(), "stream"u8.ToArray());

        Assert.Null(await other.LoadAsync("key", CancellationToken.None));
        Assert.Null(await other.GetPendingAsync(CancellationToken.None));
        Assert.Equal("stream"u8.ToArray(), await stream.FindByKeyAsync("key"u8.ToArray()));
        await using var firstLease = await store.AcquireDispatchLeaseAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var secondLease = await other.AcquireDispatchLeaseAsync(timeout.Token);
    }

    [Fact]
    public void AggregateDatabase_RejectsAnotherOwnerUntilDisposed()
    {
        using var fixture = new StoreFixture();
        using (var first = fixture.CreateProvider())
        using (var firstScope = first.CreateScope())
        using (var second = fixture.CreateProvider())
        using (var secondScope = second.CreateScope())
        {
            firstScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
            Assert.Throws<RocksDbException>(() =>
                secondScope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>());
        }

        using var reopened = fixture.CreateProvider();
        using var scope = reopened.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>());
    }

    [Fact]
    public async Task MappedProjector_AutomaticallyDispatchesPendingOutput()
    {
        using var fixture = new StoreFixture();
        var producer = Substitute.For<IKafkaProducer>();
        var published = new TaskCompletionSource<KafkaHeaders>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", Arg.Any<State>(), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                published.TrySetResult(call.Arg<KafkaHeaders>());
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        using var provider = fixture.CreateProvider(producer);
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<string, State>>();
        var (snapshot, output) = Transition("key", 1, 5);
        await store.CommitAsync("key", snapshot, null, output, CancellationToken.None);

        var app = Substitute.For<IApplicationBuilder>();
        app.ApplicationServices.Returns(provider);
        app.MapProjector<string, State, StateProjector>(options =>
        {
            options.EventsTopic = "events";
            options.StateTopic = "state";
            options.ErrorTopic = "errors";
        });
        var dispatcher = provider.GetServices<IHostedService>()
            .Single(service => service.GetType().Name == "AggregateOutboxDispatcher");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await dispatcher.StartAsync(timeout.Token);
            var headers = await published.Task.WaitAsync(timeout.Token);
            Assert.Equal(output.Id.ToString("D"), headers.Get("x-aggregate-outbox-id"));
            Assert.Equal("1", headers.Get("x-aggregate-revision"));
            while (await store.GetPendingAsync(timeout.Token) is not null)
            {
                await Task.Delay(20, timeout.Token);
            }
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private static (AggregateSnapshot<State> Snapshot, AggregateOutboxMessage<string, State> Output)
        Transition(string key, long revision, long offset)
    {
        var source = new AggregatePartition("events", 0);
        var state = new State { Value = (int)revision };
        return (new AggregateSnapshot<State>(state, revision, new Dictionary<AggregatePartition, long> { [source] = offset }),
            new AggregateOutboxMessage<string, State>(Guid.NewGuid(), "state", key, state, revision, "trace", source, offset));
    }

    public sealed class State
    {
        public int Value { get; set; }
    }

    public sealed class OtherState
    {
        public int Value { get; set; }
    }

    private sealed class StateProjector : IAggregateProjector<string, State>
    {
        public Task<ApplyResults<State>> ApplyAsync(KafkaContext context, string key, State? current, CancellationToken cancellationToken) =>
            Task.FromResult(ApplyResults<State>.Ok(new State { Value = (current?.Value ?? 0) + 1 }));
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "MinimalKafka.RocksDB.Tests", Guid.NewGuid().ToString("N"));

        public ServiceProvider CreateProvider(IKafkaProducer? producer = null)
        {
            var services = new ServiceCollection().AddLogging();
            services.AddMinimalKafka(builder => builder.WithRocksDB(options => options.DataPath = _path));
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            if (producer is not null)
            {
                services.AddSingleton(producer);
            }
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public void Dispose()
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }
        }
    }
}
