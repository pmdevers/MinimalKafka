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
        var store = Substitute.For<IAggregateStore<string, ExampleUser>>();
        store.GetAsync("user-1", CancellationToken.None).Returns(Task.FromResult<Aggregate<ExampleUser>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
        services.AddSingleton(Substitute.For<IAggregateProjector<string, ExampleUser>>());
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
                    Key = "user-1"u8.ToArray(),
                    Value = JsonSerializer.SerializeToUtf8Bytes(new ExampleUserCreated("Pat")),
                    Headers = []
                }
            }, producer, provider, CancellationToken.None);
        context.Headers.Set(AggregateHeaders.EventTypeHeaderName, typeof(ExampleUserCreated).Name);

        await provider.GetRequiredService<TopicRegistry>().Topics["input-events"].Handler(context);

        Assert.Equal(1, configureCount);
        await store.Received(1).SaveAsync("user-1", Arg.Is<ExampleUser>(user => user.UserId == "user-1" && user.Name == "Pat"), 7, CancellationToken.None);
        await producer.Received(1).ProduceAsync("output-state", "user-1", Arg.Is<ExampleUser>(user => user.UserId == "user-1" && user.Name == "Pat"), null, null, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapProjector_BindsNonStringKeyToTypedStore(bool useExplicitMapping)
    {
        var key = Guid.Parse("eb1903f3-56a5-4ba2-94fc-778301c4242a");
        var store = Substitute.For<IAggregateStore<Guid, int>>();
        store.GetAsync(key, CancellationToken.None).Returns(Task.FromResult<Aggregate<int>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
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

        var handler = provider.GetRequiredService<TopicRegistry>().Topics["counter-events"].Handler;
        Assert.DoesNotContain("MinimalKafka.Runtime.HandlerAdapter", handler.Method.DeclaringType!.FullName);
        await handler(context);

        await store.Received(1).SaveAsync(key, 4, 8, CancellationToken.None);
        await producer.Received(1).ProduceAsync("counter-state", key, 4, null, null, CancellationToken.None);
    }

    [Fact]
    public async Task GeneratedProcessAsync_UsesCurrentProjectorAndSkipsAppliedOffsets()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        store.GetAsync("first", token).Returns(Task.FromResult<Aggregate<int>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
        using var provider = services.BuildServiceProvider();
        var context = CreateScopedContext(provider, producer, "first");
        var options = new AggregateProcessorOptions { StateTopic = "scoped-state", ErrorTopic = "scoped-errors" };
        var projector = new ScopedDependencyProjector(new ScopedProjectorDependency { Increment = 3 });

        await projector.ProcessAsync(context, "first", options, token);
        store.GetAsync("first", token).Returns(Task.FromResult<Aggregate<int>?>(new Aggregate<int>(5, 1)));
        await projector.ProcessAsync(context, "first", options, token);

        await store.Received(2).GetAsync("first", token);
        await store.Received(1).SaveAsync("first", 5, 1, token);
        await producer.Received(1).ProduceAsync("scoped-state", "first", 5, null, null, token);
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
        store.GetAsync("message-key", CancellationToken.None).Returns(Task.FromResult<Aggregate<string>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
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

        await store.Received(1).SaveAsync("message-key", "message-key:new:2", 1, CancellationToken.None);
        await producer.Received(1).ProduceAsync("scoped-state", "message-key", "message-key:new:2", null, null, CancellationToken.None);
    }

    [Fact]
    public async Task MapProjector_UsesTypedProcessingAndDisposesProjector()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddScoped<ProcessingCapture>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapProjector<string, int, ProcessingProjector>(options =>
        {
            options.EventsTopic = "scoped-events";
            options.StateTopic = "scoped-state";
            options.ErrorTopic = "scoped-errors";
        });
        using var scope = provider.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var context = CreateScopedContext(scope.ServiceProvider, Substitute.For<IKafkaProducer>(), "first", cancellation.Token);
        var capture = scope.ServiceProvider.GetRequiredService<ProcessingCapture>();

        await provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context);

        Assert.Same(context, capture.Context);
        Assert.Equal("first", capture.Key);
        Assert.NotNull(capture.Options);
        Assert.Equal("scoped-state", capture.Options.StateTopic);
        Assert.Equal("scoped-errors", capture.Options.ErrorTopic);
        Assert.Equal(cancellation.Token, capture.CancellationToken);
        Assert.Equal(1, capture.Disposals);
    }

    [Fact]
    public async Task MapProjector_UsesProcessorForTwoParameterHandler()
    {
        var store = Substitute.For<IAggregateStore<string, TestUser>>();
        store.GetAsync("first", CancellationToken.None).Returns(Task.FromResult<Aggregate<TestUser>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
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

        await store.Received(1).SaveAsync("first", new TestUser("first", "Pat"), 1, CancellationToken.None);
        await producer.Received(1).ProduceAsync("state", "first", new TestUser("first", "Pat"), null, null, CancellationToken.None);
    }

    [Fact]
    public async Task MapProjector_ResolvesProjectorDependenciesFromMessageScope()
    {
        var store = Substitute.For<IAggregateStore<string, int>>();
        store.GetAsync(Arg.Any<string>(), CancellationToken.None).Returns(Task.FromResult<Aggregate<int>?>(null));
        var producer = Substitute.For<IKafkaProducer>();
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        services.AddSingleton(store);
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

        await store.Received(2).SaveAsync("first", 5, 1, CancellationToken.None);
        await store.Received(1).SaveAsync("second", 9, 1, CancellationToken.None);
        await producer.Received(2).ProduceAsync("scoped-state", "first", 5, null, null, CancellationToken.None);
        await producer.Received(1).ProduceAsync("scoped-state", "second", 9, null, null, CancellationToken.None);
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

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<TopicRegistry>().Topics["scoped-events"].Handler(context));

        Assert.Equal(1, dependency.Disposals);
        scope.Dispose();
        Assert.Equal(1, dependency.Disposals);
    }

    private static KafkaContext CreateScopedContext(IServiceProvider services, IKafkaProducer producer, string key, CancellationToken cancellationToken = default)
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
            }, producer, services, cancellationToken);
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

    public void Dispose() => dependency.Disposals++;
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
    public AggregateProcessorOptions? Options { get; set; }
    public CancellationToken CancellationToken { get; set; }
    public int Disposals { get; set; }
}

public sealed class ProcessingProjector(ProcessingCapture capture) : IAggregateProjector<string, int>, IDisposable
{
    public Task<ApplyResults<int>> ApplyAsync(KafkaContext context, string key, int current, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The typed processing method should be called instead.");

    public Task ProcessAsync(KafkaContext context, string key, AggregateProcessorOptions options, CancellationToken cancellationToken)
    {
        capture.Context = context;
        capture.Key = key;
        capture.Options = options;
        capture.CancellationToken = cancellationToken;
        return Task.CompletedTask;
    }

    public void Dispose() => capture.Disposals++;
}
