using Confluent.Kafka;
using Examples.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream.Aggregate;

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

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        return services.BuildServiceProvider();
    }
}
