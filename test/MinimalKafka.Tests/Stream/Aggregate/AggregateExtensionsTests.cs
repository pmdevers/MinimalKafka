using Confluent.Kafka;
using Examples.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Middleware.Resilience;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream.Aggregate;
using System.Text;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class AggregateExtensionsTests
{
    [Theory]
    [InlineData(null, "users", "errors", "options.EventsTopic")]
    [InlineData("events", null, "errors", "options.StateTopic")]
    [InlineData("events", "users", null, "options.ErrorTopic")]
    [InlineData(" ", "users", "errors", "options.EventsTopic")]
    [InlineData("events", " ", "errors", "options.StateTopic")]
    [InlineData("events", "users", "\t", "options.ErrorTopic")]
    public void MapProjector_ShouldRejectInvalidTopicsBeforeRegisteringHandler(
        string? eventsTopic,
        string? stateTopic,
        string? errorTopic,
        string parameterName)
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var exception = Assert.ThrowsAny<ArgumentException>(() =>
            app.MapProjector<CounterProjector>(options =>
            {
                options.EventsTopic = eventsTopic!;
                options.StateTopic = stateTopic!;
                options.ErrorTopic = errorTopic!;
            }));

        Assert.Equal(parameterName, exception.ParamName);
        Assert.Empty(provider.GetRequiredService<TopicRegistry>().Topics);
    }

    [Fact]
    public void MapProjector_ShouldRegisterWithExplicitTopicConfiguration()
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var builder = app.MapProjector<CounterProjector>(options =>
        {
            options.EventsTopic = "custom-events";
            options.StateTopic = "custom-users";
            options.ErrorTopic = "custom-errors";
        });

        Assert.Equal("custom-events", builder.Topic);
        Assert.Contains("custom-events", provider.GetRequiredService<TopicRegistry>().Topics.Keys);
    }

    [Fact]
    public async Task Dispatcher_HandlesMappedAndExplicitStoresIndependentlyWithoutDuplicates()
    {
        var blockedStore = Substitute.For<IAggregateStore<Guid, int>>();
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new TaskCompletionSource<IAsyncDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        blockedStore.AcquireDispatchLeaseAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            blocked.TrySetResult(true);
            return lease.Task.WaitAsync(call.Arg<CancellationToken>());
        });
        var store = new InMemoryAggregateStore<string, string>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, string>(Guid.NewGuid(), "state", "key", "value", 1, null, source, 5);
        await store.CommitAsync("key",
            new AggregateSnapshot<string>("value", 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", "value", Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult(true);
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka();
        services.AddAggregateOutbox<Guid, int>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddSingleton(blockedStore);
        services.AddSingleton<IAggregateStore<string, string>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var dispatcher = provider.GetServices<IHostedService>().OfType<AggregateOutboxDispatcher>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await dispatcher.StartAsync(timeout.Token);
            await blocked.Task.WaitAsync(timeout.Token);
            IApplicationBuilder app = new ApplicationBuilder(provider);
            app.MapProjector<CounterProjector>(options =>
            {
                options.EventsTopic = "counter-events";
                options.StateTopic = "counter-state";
                options.ErrorTopic = "counter-errors";
            });
            app.MapProjector<KeyAwareProjector>(options =>
            {
                options.EventsTopic = "string-events";
                options.StateTopic = "string-state";
                options.ErrorTopic = "string-errors";
            });

            await published.Task.WaitAsync(timeout.Token);
            while (await store.GetPendingAsync(timeout.Token) is not null)
            {
                await Task.Delay(20, timeout.Token);
            }
            _ = blockedStore.Received(1).AcquireDispatchLeaseAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AddAggregateOutbox_DispatchesWithoutMinimalKafkaOrProjector()
    {
        var store = new InMemoryAggregateStore<string, string>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, string>(Guid.NewGuid(), "state", "key", "value", 1, null, source, 5);
        await store.CommitAsync("key",
            new AggregateSnapshot<string>("value", 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", "value", Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult(true);
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        var services = new ServiceCollection().AddLogging();
        services.AddAggregateOutbox<string, string>();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddSingleton<IAggregateStore<string, string>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var dispatcher = provider.GetServices<IHostedService>().OfType<AggregateOutboxDispatcher>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await dispatcher.StartAsync(timeout.Token);
            await published.Task.WaitAsync(timeout.Token);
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

    [Fact]
    public async Task WithTransform_PublishesMappedStateAndKeepsStoredState()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "state", "key", 3, 1, null, source, 5);
        await store.CommitAsync("key",
            new AggregateSnapshot<int>(3, 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddSingleton<IAggregateStore<string, int>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<string, int, CountingProjector>(options =>
        {
            options.EventsTopic = "events";
            options.StateTopic = "state";
            options.ErrorTopic = "errors";
        }).WithTransform((int count) => $"count: {count}");

        var dispatcher = ActivatorUtilities.CreateInstance<AggregateOutboxDispatcher<string, int>>(provider);
        Assert.True(await dispatcher.DispatchOnceAsync(CancellationToken.None));

        await producer.Received(1).ProduceAsync("state", "key", Utf8("count: 3"), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>());
        Assert.Equal(3, (await store.LoadAsync("key", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task WithTransform_AnInstanceWithoutTheTransformPublishesTheMappedOutput()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka();
        using var processing = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(processing);
        app.MapProjector<CountingProjector>().WithTransform((int count) => new Summary(count));
        await ProcessAsync(processing, store);

        var producer = Substitute.For<IKafkaProducer>();
        KafkaHeaders? headers = null;
        byte[]? value = null;
        producer.ProduceAsync("state", "key", Arg.Any<byte[]>(), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                value = call.Arg<byte[]>();
                headers = call.Arg<KafkaHeaders>();
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        var other = new ServiceCollection().AddLogging();
        other.AddSingleton<IKafkaProducer>(producer);
        other.AddSingleton<IAggregateStore<string, int>>(store);
        using var publishing = other.BuildServiceProvider();

        var dispatcher = ActivatorUtilities.CreateInstance<AggregateOutboxDispatcher<string, int>>(publishing);
        Assert.True(await dispatcher.DispatchOnceAsync(CancellationToken.None));

        Assert.Equal("{\"Count\":1}", Encoding.UTF8.GetString(value!));
        Assert.Equal("Summary", headers!.Get("x-event-type"));
        Assert.Equal(1, (await store.LoadAsync("key", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task WithTransform_AppliesWhenDispatcherStartsBeforeMapping()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "state", "key", 3, 1, null, source, 5);
        await store.CommitAsync("key",
            new AggregateSnapshot<int>(3, 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        producer.ProduceAsync("state", "key", Utf8("count: 3"), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult(true);
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            });
        using var applicationStarted = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(applicationStarted.Token);
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka();
        services.AddSingleton(lifetime);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddSingleton<IAggregateStore<string, int>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var dispatcher = provider.GetServices<IHostedService>().OfType<AggregateOutboxDispatcher>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await dispatcher.StartAsync(timeout.Token);
            IApplicationBuilder app = new ApplicationBuilder(provider);
            var builder = app.MapProjector<CountingProjector>();
            await Task.Delay(200, timeout.Token);
            Assert.Empty(producer.ReceivedCalls());

            builder.WithTransform((int count) => $"count: {count}");
            await applicationStarted.CancelAsync();

            await published.Task.WaitAsync(timeout.Token);
            Assert.Single(producer.ReceivedCalls());
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WithTransform_MatchesStateTopicsAfterTopicNaming()
    {
        var store = new InMemoryAggregateStore<string, int>();
        var source = new AggregatePartition("events", 0);
        var message = new AggregateOutboxMessage<string, int>(Guid.NewGuid(), "users", "key", 3, 1, null, source, 5);
        await store.CommitAsync("key",
            new AggregateSnapshot<int>(3, 1, new Dictionary<AggregatePartition, long> { [source] = 5 }),
            null, message, CancellationToken.None);
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection().AddLogging();
        services.AddMinimalKafka(kafka => kafka.WithTopicNaming(options => options.Lowercase = true));
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddSingleton<IAggregateStore<string, int>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        ProjectorBuilder Map(string eventsTopic, string stateTopic) =>
            app.MapProjector<string, int, CountingProjector>(options =>
            {
                options.EventsTopic = eventsTopic;
                options.StateTopic = stateTopic;
                options.ErrorTopic = "errors";
            });
        Map("first-events", "Users").WithTransform((int count) => $"count: {count}");
        var second = Map("second-events", "users");

        var dispatcher = ActivatorUtilities.CreateInstance<AggregateOutboxDispatcher<string, int>>(provider);
        Assert.True(await dispatcher.DispatchOnceAsync(CancellationToken.None));

        await producer.Received(1).ProduceAsync("users", "key", Utf8("count: 3"), Arg.Any<KafkaHeaders>(), null, Arg.Any<CancellationToken>());
        Assert.Throws<InvalidOperationException>(() => second.WithTransform((int count) => count));
    }

    [Fact]
    public async Task WithTransform_NullResultSavesNothing()
    {
        var store = new InMemoryAggregateStore<string, int>();
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<CountingProjector>().WithTransform((int count) => (string)null!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(provider, store));

        Assert.Null(await store.LoadAsync("key", CancellationToken.None));
        Assert.Null(await store.GetPendingAsync(CancellationToken.None));
    }

    [Fact]
    public void WithTransform_ShouldRejectWrongStateTypeAndSecondTransform()
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var builder = app.MapProjector<CountingProjector>();

        Assert.Throws<InvalidOperationException>(() => builder.WithTransform((string state) => state));
        builder.WithTransform((int count) => count);
        Assert.Throws<InvalidOperationException>(() => builder.WithTransform((int count) => count));
    }

    [Fact]
    public void WithTransform_CanBeFollowedByDeadLetterAndRetry()
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        app.MapProjector<CountingProjector>()
            .WithTransform((int count) => $"count: {count}")
            .WithDeadLetter()
            .WithRetry();

        Assert.Equal(2, provider.GetRequiredService<TopicRegistry>().Topics["events"].Middleware.Count);
    }

    private sealed class CountingProjector : IAggregateProjector<string, int>, IAggregateProjectorMapping
    {
        static ProjectorBuilder IAggregateProjectorMapping.MapProjector(
            IApplicationBuilder builder, Action<AggregateProcessorOptions>? config) =>
            builder.MapProjector<string, int, CountingProjector>(options =>
            {
                options.EventsTopic = "events";
                options.StateTopic = "state";
                options.ErrorTopic = "errors";
            });

        public Task<ApplyResults<int>> ApplyAsync(
            KafkaContext context, string key, int current, CancellationToken cancellationToken) =>
            Task.FromResult(ApplyResults<int>.Ok(current + 1));
    }

    private sealed record Summary(int Count);

    private static byte[] Utf8(string expected) =>
        Arg.Is<byte[]>(value => Encoding.UTF8.GetString(value) == expected);

    private static Task ProcessAsync(IServiceProvider services, IAggregateStore<string, int> store)
    {
        var context = new KafkaContext(new ConsumeResult<byte[], byte[]>
        {
            Topic = "events",
            Message = new Message<byte[], byte[]> { Key = [], Value = [], Headers = [] }
        }, Substitute.For<IKafkaProducer>(), services, CancellationToken.None);
        context.Headers.Set("x-event-type", "increment");
        var processor = new AggregateProcessor<string, int>(store, new CountingProjector(),
            new AggregateProcessorOptions { StateTopic = "state", ErrorTopic = "errors" });
        return processor.ProcessAsync(context, "key", CancellationToken.None);
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        return services.BuildServiceProvider();
    }
}
