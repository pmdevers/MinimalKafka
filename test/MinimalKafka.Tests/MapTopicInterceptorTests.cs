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

        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "typed", probe);

        Assert.Equal("k|v|7||True", probe.Result);
    }

    [Fact]
    public async Task MapTopic_WithInterceptedVoidMethodGroup_ShouldInvokeHandler()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddMinimalKafka();
        builder.Services.AddSingleton(new Probe());
        await using var app = builder.Build();

        app.MapTopic("void", HandleVoid);

        var probe = app.Services.GetRequiredService<Probe>();
        await Invoke(app, "void", probe);

        Assert.Equal("k:v", probe.Result);
    }

    private static void HandleVoid(string key, string value, Probe probe) => probe.Result = $"{key}:{value}";

    private static async Task Invoke(WebApplication app, string topic, Probe probe)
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
    }

    internal sealed class Probe
    {
        public string? Result { get; set; }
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
