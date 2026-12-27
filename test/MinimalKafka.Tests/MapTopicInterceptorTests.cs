using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Attributes;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using System.Text;

namespace MinimalKafka.Tests;

public class MapTopicInterceptorTests
{
    [Fact]
    public void MapTopic_WithLambda_ShouldBeIntercepted()
    {
        Assert.NotNull(typeof(MapTopicInterceptorTests).Assembly.GetType("MinimalKafka.Generated.MapTopicInterceptors"));
    }

    [Fact]
    public async Task MapTopic_WithInterceptedLambda_ShouldBindWithoutReflection()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic("typed", async (
            [FromKey] string key,
            [FromValue] string value,
            [FromHeader(Name = "count")] int count,
            [FromHeader(Name = "missing")] int? missing,
            Probe probe,
            CancellationToken token) =>
        {
            await Task.Yield();
            probe.Result = $"{key}|{value}|{count}|{missing}|{token.CanBeCanceled}";
        });

        AssertIntercepted(app, "typed");
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "typed", probe);

        Assert.Equal("k|v|7||True", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithNullableContext_ShouldBindCurrentContext()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        KafkaContext? received = null;
        app.MapTopic("nullable-context", (KafkaContext? value, Probe probe) =>
        {
            received = value;
            probe.Result = "called";
        });
        app.MapTopic("context", (KafkaContext context, Probe probe) =>
        {
            received = context;
            probe.Result = "called";
        });

        var probe = app.Services.GetRequiredService<Probe>();
        foreach (var topic in new[] { "nullable-context", "context" })
        {
            received = null;
            AssertIntercepted(app, topic);
            var context = await Invoke(app, topic, probe);
            Assert.Same(context, received);
        }
    }

    [Fact]
    public async Task MapTopic_WithInterceptedVoidMethodGroup_ShouldInvokeHandler()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic("void", HandleVoid);

        AssertIntercepted(app, "void");
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "void", probe);

        Assert.Equal("k:v", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithNamedArgumentsAndCastLambda_ShouldBeIntercepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic(handler: (Action<string, string, Probe>)((key, value, probe) =>
            probe.Result = $"{key}:{value}"), topic: "cast");

        AssertIntercepted(app, "cast");
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "cast", probe);
        Assert.Equal("k:v", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithCustomDelegateCast_ShouldBeIntercepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic("custom", (CustomHandler)HandleVoid);

        AssertIntercepted(app, "custom");
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "custom", probe);
        Assert.Equal("k:v", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithNamedMethodGroupAndParenthesizedLambda_ShouldBeIntercepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic(handler: HandleVoid, topic: "named");
        app.MapTopic("parenthesized", ((string key, string value, Probe probe) =>
        {
            probe.Result = $"{key}:{value}";
        }));

        var probe = app.Services.GetRequiredService<Probe>();
        foreach (var topic in new[] { "named", "parenthesized" })
        {
            AssertIntercepted(app, topic);
            await Invoke(app, topic, probe);
            Assert.Equal("k:v", probe.Result);
        }
    }

    [Fact]
    public async Task MapTopic_WithVariantDelegateCast_ShouldUseRuntimeAdapter()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        builder.Services.AddSingleton<object>("service");
        await using var app = builder.Build();

        app.MapTopic("variant", (Action<string, Probe>)HandleVariant);

        var handler = app.Services.GetRequiredService<TopicRegistry>().Topics["variant"].Handler;
        Assert.Contains("MinimalKafka.Runtime.HandlerAdapter", handler.Method.DeclaringType!.FullName);
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "variant", probe);
        Assert.Equal("service", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithInterfaceMethodGroup_ShouldUseRuntimeAdapterAndImplementationBinding()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        var probe = new Probe();
        await using var app = builder.Build();

        IInterfaceHandler handler = new FromValueHandler(probe);
        app.MapTopic("interface", handler.Handle);

        var registeredHandler = app.Services.GetRequiredService<TopicRegistry>().Topics["interface"].Handler;
        Assert.Contains("MinimalKafka.Runtime.HandlerAdapter", registeredHandler.Method.DeclaringType!.FullName);
        await Invoke(app, "interface", probe);
        Assert.Equal("v", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithGenericContainingType_ShouldUseRuntimeAdapter()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        builder.Services.AddSingleton(new GenericOuter<int>.Middle.Payload());
        await using var app = builder.Build();

        GenericOuter<int>.MapTopics(app);

        var probe = app.Services.GetRequiredService<Probe>();
        foreach (var topic in new[] { "nested-parameter", "nested-delegate" })
        {
            var handler = app.Services.GetRequiredService<TopicRegistry>().Topics[topic].Handler;
            Assert.Contains("MinimalKafka.Runtime.HandlerAdapter", handler.Method.DeclaringType!.FullName);
            probe.Result = null;
            await Invoke(app, topic, probe);
            Assert.Equal("nested", probe.Result);
        }
    }

    [Fact]
    public async Task MapTopic_WithClosedGenericContainingType_ShouldBeIntercepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        builder.Services.AddSingleton(new GenericOuter<int>.Middle.Payload());
        await using var app = builder.Build();

        app.MapTopic("closed-nested", (GenericOuter<int>.Middle.Payload payload, Probe probe) =>
        {
            probe.Result = payload.Value;
        });

        AssertIntercepted(app, "closed-nested");
        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "closed-nested", probe);
        Assert.Equal("nested", probe.Result);
    }

    private static void AssertIntercepted(WebApplication app, string topic)
    {
        var handler = app.Services.GetRequiredService<TopicRegistry>().Topics[topic].Handler;
        Assert.Contains("MinimalKafka.Generated.MapTopicInterceptors", handler.Method.DeclaringType!.FullName);
    }

    internal delegate void CustomHandler(string key, string value, Probe probe);

    private static void HandleVoid(string key, string value, Probe probe) => probe.Result = $"{key}:{value}";

    private static void HandleVariant(object service, Probe probe) => probe.Result = service.ToString();

    private static async Task<KafkaContext> Invoke(WebApplication app, string topic, Probe probe)
    {
        await using var scope = app.Services.CreateAsyncScope();
        using var cts = new CancellationTokenSource();
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = topic,
                Message = new Message<byte[], byte[]>
                {
                    Key = Encoding.UTF8.GetBytes("k"),
                    Value = Encoding.UTF8.GetBytes("v"),
                    Headers = [new Header("count", Encoding.UTF8.GetBytes("7"))],
                },
            },
            new NoProducer(),
            scope.ServiceProvider,
            cts.Token);

        await app.Services.GetRequiredService<TopicRegistry>().Topics[topic].Handler(context);
        Assert.NotNull(probe.Result);
        return context;
    }

    internal sealed class Probe
    {
        public string? Result { get; set; }
    }

    private interface IInterfaceHandler
    {
        void Handle(string payload);
    }

    private sealed class FromValueHandler(Probe probe) : IInterfaceHandler
    {
        public void Handle([FromValue] string payload) => probe.Result = payload;
    }

    internal static class GenericOuter<T>
    {
        internal static void MapTopics(WebApplication app)
        {
            app.MapTopic("nested-parameter", (Middle.Payload payload, Probe probe) =>
            {
                probe.Result = payload.Value;
            });
            app.MapTopic("nested-delegate", (Middle.Handler)((Probe probe) => probe.Result = "nested"));
        }

        internal static class Middle
        {
            internal sealed class Payload
            {
                public string Value => "nested";
            }

            internal delegate void Handler(Probe probe);
        }
    }

    private sealed class NoProducer : IKafkaProducer
    {
        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic,
            TKey key,
            TValue value,
            KafkaHeaders? headers = null,
            string? format = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
