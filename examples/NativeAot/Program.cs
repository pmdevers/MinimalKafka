using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MinimalKafka;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using MinimalKafka.Stream.Aggregate;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

var selfTest = args.Contains("--self-test", StringComparer.Ordinal);
var topicPrefix = Environment.GetEnvironmentVariable("NATIVE_AOT_TOPIC_PREFIX") ?? "";
string Topic(string name) => topicPrefix + name;
var builder = Host.CreateApplicationBuilder(args.Where(arg => arg != "--self-test").ToArray());
builder.Services.AddSingleton<IAggregateStore<string, int>, CounterStore>();
builder.Services.AddScoped<CounterMultiplier>();
builder.Services.AddMinimalKafka(kafka =>
{
    kafka.WithConfiguration(options =>
    {
        options.Common["bootstrap.servers"] = Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP_SERVERS") ?? "localhost:9092";
        options.Consumer["group.id"] = topicPrefix + "minimal-kafka-native-aot";
        options.Consumer["auto.offset.reset"] = "earliest";
    });
});
builder.Services.Configure<SerializationOptions>(options =>
    options.Json.TypeInfoResolverChain.Insert(0, ExampleJsonContext.Default));

using var host = builder.Build();
IApplicationBuilder app = new ApplicationBuilder(host.Services);

app.MapTopic(Topic("aot-messages"), (string key, string value) =>
{
    Console.WriteLine($"Topic: {key} = {value}");
});

app.MapStream<string, string>(Topic("aot-stream"))
    .Into((_, key, value) =>
    {
        Console.WriteLine($"Stream: {key} = {value}");
        return Task.CompletedTask;
    });

app.MapProjector<CounterProjector>(options =>
{
    options.EventsTopic = Topic("aot-counter-events");
    options.StateTopic = Topic("aot-counter-state");
    options.ErrorTopic = Topic("aot-counter-errors");
});

if (selfTest)
{
    await RunSelfTestAsync(host.Services, topicPrefix);
    return;
}

await host.RunAsync();

static async Task RunSelfTestAsync(IServiceProvider services, string topicPrefix)
{
    var topics = services.GetRequiredService<ITopicRegistry>().GetTopics();
    foreach (var topic in new[] { topicPrefix + "aot-messages", topicPrefix + "aot-stream", topicPrefix + "aot-counter-events" })
    {
        if (!topics.Contains(topic, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Missing topic registration: {topic}");
        }
    }

    await using var scope = services.CreateAsyncScope();
    var producer = new SelfTestProducer();
    var context = new KafkaContext(
        new ConsumeResult<byte[], byte[]>
        {
            Topic = topicPrefix + "aot-counter-events",
            Offset = new Offset(1),
            Message = new Message<byte[], byte[]>
            {
                Key = Encoding.UTF8.GetBytes("counter-1"),
                Value = JsonSerializer.SerializeToUtf8Bytes(new Increment(3), ExampleJsonContext.Default.Increment),
                Headers = []
            }
        },
        producer,
        scope.ServiceProvider,
        CancellationToken.None);
    AggregateHeaders.SetEventType(context.Headers, nameof(Increment));

    var options = new AggregateProcessorOptions
    {
        EventsTopic = topicPrefix + "aot-counter-events",
        StateTopic = topicPrefix + "aot-counter-state",
        ErrorTopic = topicPrefix + "aot-counter-errors"
    };
    var projector = ActivatorUtilities.CreateInstance<CounterProjector>(scope.ServiceProvider);
    await projector.ProcessAsync(context, "counter-1", options, CancellationToken.None);

    var stored = await scope.ServiceProvider.GetRequiredService<IAggregateStore<string, int>>()
        .GetAsync("counter-1", CancellationToken.None);
    if (stored?.State != 6 || producer.Topic != options.StateTopic || producer.Value is not 6)
    {
        throw new InvalidOperationException("The generated projector did not produce the expected state.");
    }

    var serializer = scope.ServiceProvider.GetRequiredService<IKafkaSerializerRegistry>().Get(null);
    var payload = await serializer.SerializeAsync(stored.State, options.StateTopic, new KafkaHeaders(), CancellationToken.None);
    if (JsonSerializer.Deserialize(payload, ExampleJsonContext.Default.Int32) != 6)
    {
        throw new InvalidOperationException("The configured JSON serializer produced an unexpected value.");
    }

    Console.WriteLine("Self-test passed.");
}

public sealed class CounterMultiplier
{
    public int Value => 2;
}

[AggregateProjector<string, int>]
public partial class CounterProjector(CounterMultiplier multiplier)
{
    public ApplyResults<int> Apply(int current, Increment value) =>
        ApplyResults<int>.Ok(current + value.Amount * multiplier.Value);
}

public sealed record Increment(int Amount);

[JsonSerializable(typeof(Increment))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(AggregateError))]
internal partial class ExampleJsonContext : JsonSerializerContext;

public sealed class CounterStore : IAggregateStore<string, int>
{
    private readonly Dictionary<string, Aggregate<int>> _states = new(StringComparer.Ordinal);

    public Task<Aggregate<int>?> GetAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(_states.GetValueOrDefault(key));

    public Task SaveAsync(string key, int state, long offset, CancellationToken cancellationToken)
    {
        _states[key] = new Aggregate<int>(state, offset);
        return Task.CompletedTask;
    }
}

internal sealed class SelfTestProducer : IKafkaProducer
{
    public string? Topic { get; private set; }
    public object? Value { get; private set; }

    public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
        string topic,
        TKey key,
        TValue value,
        KafkaHeaders? headers = null,
        string? format = null,
        CancellationToken cancellationToken = default)
    {
        Topic = topic;
        Value = value;
        return Task.FromResult(new DeliveryResult<byte[], byte[]>());
    }
}
