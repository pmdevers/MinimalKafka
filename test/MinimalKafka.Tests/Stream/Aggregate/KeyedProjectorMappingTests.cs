using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream.Aggregate;
using System.Text.Json;
using ExampleUser = Examples.Domain.User;
using ExampleUserCreated = Examples.Features.Aggregates.UserCreated;
using ExampleUserProjector = Examples.Features.Aggregates.UserProjector;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class KeyedProjectorMappingTests
{
    [Fact]
    public async Task MapProjector_UsesSelectedProjectorAndTypedStore()
    {
        var store = Substitute.For<IAggregateStore<Guid, ExampleUser>>();
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<Guid, ExampleUser>>(store);
        services.AddSingleton(Substitute.For<IAggregateProjector<Guid, ExampleUser>>());
        using var provider = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var configureCount = 0;
        app.MapProjector<ExampleUserProjector>(options =>
        {
            configureCount++;
            options.EventsTopic = "input-events";
            options.StateTopic = "output-state";
            options.ErrorTopic = "output-errors";
        });

        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "input-events",
                Offset = new Offset(7),
                Message = new Message<byte[], byte[]>
                {
                    Key = "\"550e8400-e29b-41d4-a716-446655440000\""u8.ToArray(),
                    Value = JsonSerializer.SerializeToUtf8Bytes(new ExampleUserCreated("Pat", "user-1")),
                    Headers = []
                }
            }, producer, provider, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, typeof(ExampleUserCreated).Name);

        await provider.GetRequiredService<TopicRegistry>().Topics["input-events"].Handler(context);

        Assert.Equal(1, configureCount);
        await store.Received(1).CommitAsync(Guid.Parse("550e8400-e29b-41d4-a716-446655440000"),
            Arg.Is<AggregateSnapshot<ExampleUser>>(s => s.State.Id == Guid.Parse("550e8400-e29b-41d4-a716-446655440000") &&
                s.State.Email == "user-1" && s.State.Name == "Pat"),
            null, Arg.Is<AggregateOutboxMessage<Guid, ExampleUser>>(m => m.Topic == "output-state" && m.Offset == 7), CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapProjector_BindsNonStringKeyToTypedStore(bool useExplicitMapping)
    {
        var key = Guid.Parse("eb1903f3-56a5-4ba2-94fc-778301c4242a");
        var store = Substitute.For<IAggregateStore<Guid, int>>();
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<Guid, int>>(store);
        services.AddSingleton<CounterProjector>();
        using var provider = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        static void Configure(AggregateProcessorOptions options)
        {
            options.EventsTopic = "counter-events";
            options.StateTopic = "counter-state";
            options.ErrorTopic = "counter-errors";
        }
        if (useExplicitMapping)
        {
            app.MapProjector<Guid, int, CounterProjector>(Configure);
        }
        else
        {
            app.MapProjector<CounterProjector>(Configure);
        }
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "counter-events",
                Offset = new Offset(8),
                Message = new Message<byte[], byte[]>
                {
                    Key = JsonSerializer.SerializeToUtf8Bytes(key),
                    Value = JsonSerializer.SerializeToUtf8Bytes(new Increment(4)),
                    Headers = []
                }
            }, producer, provider, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(Increment));

        await provider.GetRequiredService<TopicRegistry>().Topics["counter-events"].Handler(context);

        await store.Received(1).CommitAsync(key, Arg.Is<AggregateSnapshot<int>>(s => s.State == 4), null,
            Arg.Is<AggregateOutboxMessage<Guid, int>>(m => m.Topic == "counter-state" && m.Offset == 8), CancellationToken.None);
    }

    [Fact]
    public async Task Processor_UsesGeneratedProjectorAndSkipsAppliedOffsets()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        store.LoadAsync("first", token).Returns(Task.FromResult<AggregateSnapshot<int>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<string, int>>(store);
        using var provider = services.BuildServiceProvider();
        var context = CreateScopedContext(provider, producer, "first");
        var options = new AggregateProcessorOptions { StateTopic = "scoped-state", ErrorTopic = "scoped-errors" };
        var projector = new ScopedDependencyProjector(new ScopedProjectorDependency { Increment = 3 });

        var processor = new AggregateProcessor<string, int>(store, projector, options);

        await processor.ProcessAsync(context, "first", token);
        store.LoadAsync("first", token).Returns(Task.FromResult<AggregateSnapshot<int>?>(
            new AggregateSnapshot<int>(5, 1, new Dictionary<AggregatePartition, long> { [new("scoped-events", 0)] = 1 })));
        await processor.ProcessAsync(context, "first", token);

        await store.Received(2).LoadAsync("first", token);
        await store.Received(1).CommitAsync("first", Arg.Is<AggregateSnapshot<int>>(s => s.State == 5), null,
            Arg.Is<AggregateOutboxMessage<string, int>>(m => m.Topic == "scoped-state"), token);
        await producer.DidNotReceiveWithAnyArgs().ProduceAsync<string, AggregateError>(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task GeneratedApplyAsync_PassesExplicitKey()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var context = CreateScopedContext(provider, Substitute.For<IKafkaProducer>(), "message-key");
        var projector = new KeyAwareProjector();

        var result = await projector.ApplyAsync(context, "explicit-key", "previous", CancellationToken.None);

        Assert.Equal("explicit-key:previous:2", result.State);
    }

    [Fact]
    public async Task MapProjector_PassesBoundKeyToApplyHandler()
    {
        var store = Substitute.For<IAggregateStore<string, string>>();
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<string, string>>(store);
        using var provider = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<KeyAwareProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        var context = CreateScopedContext(provider, producer, "message-key");

        await provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context);

        await store.Received(1).CommitAsync("message-key", Arg.Is<AggregateSnapshot<string>>(s => s.State == "message-key:new:2"), null,
            Arg.Any<AggregateOutboxMessage<string, string>>(), CancellationToken.None);
    }

    [Fact]
    public async Task MapProjector_AppliesThroughProjectorAndDisposesIt()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddScoped<ProcessingCapture>();
        var store = Substitute.For<IAggregateStore<string, int>>();
        services.AddSingleton<IAggregateStore<string, int>>(store);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<string, int, ProcessingProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        using var scope = provider.CreateScope();
        var producer = Substitute.For<IKafkaProducer>();
        var context = CreateScopedContext(scope.ServiceProvider, producer, "first");
        var capture = scope.ServiceProvider.GetRequiredService<ProcessingCapture>();

        await provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context);

        Assert.Same(context, capture.Context);
        Assert.Equal("first", capture.Key);
        Assert.Null(capture.Current);
        Assert.Equal(CancellationToken.None, capture.CancellationToken);
        await store.Received(1).CommitAsync("first", Arg.Is<AggregateSnapshot<int>>(s => s.State == 42), null,
            Arg.Any<AggregateOutboxMessage<string, int>>(), CancellationToken.None);
        Assert.Equal(1, capture.Disposals);
    }

    [Fact]
    public async Task MapProjector_UsesProcessorForTwoParameterHandler()
    {
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<string, TestUser>>(store);
        using var provider = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<string, TestUser, TestUserProjector>(options =>
        {
            options.EventsTopic = "events";
            options.StateTopic = "state";
            options.ErrorTopic = "errors";
        });
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "events",
                Offset = new Offset(1),
                Message = new Message<byte[], byte[]>
                {
                    Key = "first"u8.ToArray(),
                    Value = JsonSerializer.SerializeToUtf8Bytes(new TestUserCreated("first", "Pat")),
                    Headers = []
                }
            }, producer, provider, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(TestUserCreated));

        await provider.GetRequiredService<TopicRegistry>().Topics["events"].Handler(context);

        await store.Received(1).CommitAsync("first", Arg.Is<AggregateSnapshot<TestUser>>(s => s.State == new TestUser("first", "Pat")), null,
            Arg.Is<AggregateOutboxMessage<string, TestUser>>(m => m.Topic == "state"), CancellationToken.None);
    }

    [Fact]
    public async Task MapProjector_ResolvesProjectorDependenciesFromMessageScope()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton<IAggregateStore<string, int>>(store);
        services.AddScoped<ScopedProjectorDependency>();
        services.AddScoped<ScopedDependencyProjector>(_ => throw new InvalidOperationException("Registered projector must not be resolved."));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<ScopedDependencyProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        var handler = provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler;

        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        firstScope.ServiceProvider.GetRequiredService<ScopedProjectorDependency>().Increment = 3;
        secondScope.ServiceProvider.GetRequiredService<ScopedProjectorDependency>().Increment = 7;
        var first = CreateScopedContext(firstScope.ServiceProvider, producer, "first");
        var second = CreateScopedContext(secondScope.ServiceProvider, producer, "second");

        await handler(first);
        await handler(first);
        await handler(second);

        await store.Received(2).CommitAsync("first", Arg.Is<AggregateSnapshot<int>>(s => s.State == 5), null,
            Arg.Any<AggregateOutboxMessage<string, int>>(), CancellationToken.None);
        await store.Received(1).CommitAsync("second", Arg.Is<AggregateSnapshot<int>>(s => s.State == 9), null,
            Arg.Any<AggregateOutboxMessage<string, int>>(), CancellationToken.None);
        Assert.Equal(2, firstScope.ServiceProvider.GetRequiredService<ScopedProjectorDependency>().Disposals);
        Assert.Equal(1, secondScope.ServiceProvider.GetRequiredService<ScopedProjectorDependency>().Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapProjector_CreatesAndDisposesProjectorOnFailureRegardlessOfRegistration(bool registered)
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddScoped<ScopedProjectorDependency>();
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.LoadAsync("first", CancellationToken.None)
            .Returns(Task.FromException<AggregateSnapshot<int>?>(new IOException("store unavailable")));
        services.AddSingleton(store);
        if (registered)
        {
            services.AddScoped<ScopedDependencyProjector>(_ => throw new InvalidOperationException("Registered projector must not be resolved."));
        }
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<ScopedDependencyProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        using var scope = provider.CreateScope();
        var dependency = scope.ServiceProvider.GetRequiredService<ScopedProjectorDependency>();
        var context = CreateScopedContext(scope.ServiceProvider, Substitute.For<IKafkaProducer>(), "first");

        await Assert.ThrowsAsync<AggregateStorageException>(() =>
            provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context));

        Assert.Equal(1, dependency.Disposals);
        scope.Dispose();
        Assert.Equal(1, dependency.Disposals);
    }

    [Fact]
    public async Task MapProjector_UnresolvableStoreIsAStorageFailure()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddScoped<ScopedProjectorDependency>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<ScopedDependencyProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        using var scope = provider.CreateScope();
        var context = CreateScopedContext(scope.ServiceProvider, Substitute.For<IKafkaProducer>(), "first");

        await Assert.ThrowsAsync<AggregateStorageException>(() =>
            provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context));
    }

    private static KafkaContext CreateScopedContext(IServiceProvider services, IKafkaProducer producer, string key)
    {
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "scoped-events",
                Offset = new Offset(1),
                Message = new Message<byte[], byte[]>
                {
                    Key = System.Text.Encoding.UTF8.GetBytes(key),
                    Value = JsonSerializer.SerializeToUtf8Bytes(new ScopedProjectorEvent(2)),
                    Headers = []
                }
            }, producer, services, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, nameof(ScopedProjectorEvent));
        return context;
    }

    [Theory]
    [InlineData(null, "state", "errors", "options.EventsTopic")]
    [InlineData("events", " ", "errors", "options.StateTopic")]
    [InlineData("events", "state", null, "options.ErrorTopic")]
    public void MapProjector_RejectsInvalidTopicsBeforeRegistration(string? eventsTopic, string? stateTopic, string? errorTopic, string parameterName)
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var exception = Assert.ThrowsAny<ArgumentException>(() => app.MapProjector<ExampleUserProjector>(options =>
        {
            options.EventsTopic = eventsTopic!;
            options.StateTopic = stateTopic!;
            options.ErrorTopic = errorTopic!;
        }));

        Assert.Equal(parameterName, exception.ParamName);
        Assert.Empty(provider.GetRequiredService<TopicRegistry>().Topics);
    }
}

public sealed class ScopedProjectorDependency
{
    public int Increment { get; set; }
    public int Disposals { get; set; }
}

[AggregateProjector<string, int>]
public partial class ScopedDependencyProjector(ScopedProjectorDependency dependency) : IDisposable
{
    public ApplyResults<int> Apply(int current, ScopedProjectorEvent value) =>
        ApplyResults<int>.Ok(current + value.Amount + dependency.Increment);

    public void Dispose()
    {
        dependency.Disposals++;
        GC.SuppressFinalize(this);
    }
}

public sealed record ScopedProjectorEvent(int Amount);

[AggregateProjector<string, string>]
public partial class KeyAwareProjector
{
    public static ApplyResults<string> Apply(string key, string? current, ScopedProjectorEvent value) =>
        ApplyResults<string>.Ok($"{key}:{current ?? "new"}:{value.Amount}");
}

public sealed class ProcessingCapture
{
    public KafkaContext? Context { get; set; }
    public string? Key { get; set; }
    public int? Current { get; set; }
    public CancellationToken CancellationToken { get; set; }
    public int Disposals { get; set; }
}

public sealed class ProcessingProjector(ProcessingCapture capture) : IAggregateProjector<string, int>, IDisposable
{
    public Task<ApplyResults<int>> ApplyAsync(KafkaContext context, string key, int current, CancellationToken cancellationToken)
    {
        capture.Context = context;
        capture.Key = key;
        capture.Current = current == 0 ? null : current;
        capture.CancellationToken = cancellationToken;
        return Task.FromResult(ApplyResults<int>.Ok(42));
    }

    public void Dispose() => capture.Disposals++;
}
