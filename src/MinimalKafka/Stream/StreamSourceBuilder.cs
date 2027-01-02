using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;

namespace MinimalKafka.Stream;

/// <summary>
/// Fluent builder for a typed Kafka stream source.
/// </summary>
public sealed class StreamSourceBuilder<TKey, TValue>
{
    private readonly IApplicationBuilder _builder;
    private readonly TopicRegistry _topicRegistry;
    private readonly StreamTopologyCompiler _topologyCompiler;
    private readonly string _topicName;
    private string? _topologyName;

    internal StreamSourceBuilder(
        IApplicationBuilder builder,
        TopicRegistry topicRegistry,
        StreamTopologyCompiler topologyCompiler,
        string topicName)
    {
        _builder = builder;
        _topicRegistry = topicRegistry;
        _topologyCompiler = topologyCompiler;
        _topicName = topicName;
    }

    /// <summary>The physical Kafka topic mapped by this stream.</summary>
    public string TopicName => _topicName;

    /// <summary>
    /// Assigns a stable, application-unique name to the topology registered by this builder.
    /// Keep the name unchanged across restarts to retain the same task-store identity.
    /// </summary>
    public StreamSourceBuilder<TKey, TValue> WithTopologyName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _topologyName = name;
        return this;
    }

    /// <summary>Divides the stream into epoch-aligned tumbling event-time windows.</summary>
    /// <param name="size">The window length, a positive whole number of milliseconds.</param>
    /// <param name="grace">How far stream time may pass a window end while late records are still accepted.</param>
    /// <param name="timestamp">Extracts the event time; the Kafka record timestamp is used when omitted.</param>
    public WindowedStreamBuilder<TKey, TValue> Window(
        TimeSpan size,
        TimeSpan grace = default,
        Func<StreamContext, TKey, TValue, DateTimeOffset>? timestamp = null) =>
        new(_topologyCompiler, (_topicName, _topologyName), size, grace, timestamp);

    /// <summary>Creates a key-based join against another topic.</summary>
    public StreamJoinBuilder<TKey, TValue, TOtherKey, TOtherValue> Join<TOtherKey, TOtherValue>(string topic) =>
        new(_builder, _topicRegistry, _topologyCompiler, _topicName, ResolveTopic(topic), innerJoin: false, _topologyName);

    /// <summary>Creates an inner key-based join against another topic.</summary>
    public StreamJoinBuilder<TKey, TValue, TOtherKey, TOtherValue> InnerJoin<TOtherKey, TOtherValue>(string topic) =>
        new(_builder, _topicRegistry, _topologyCompiler, _topicName, ResolveTopic(topic), innerJoin: true, _topologyName);

    /// <summary>Registers a terminal processor for the stream.</summary>
    public void Into(Func<StreamContext, TKey, TValue, Task> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        RegisterStage(StreamOperatorKind.Process, processor);
    }

    /// <summary>Registers branching behavior for the stream.</summary>
    public void Branch(Action<StreamBranchBuilder<TKey, TValue>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var branches = new StreamBranchBuilder<TKey, TValue>();
        configure(branches);

        var definitions = branches.Branches.ToArray();
        var defaultHandler = branches.DefaultHandler;
        if (definitions.Length == 0 && defaultHandler is null)
        {
            throw new InvalidOperationException(
                $"Branch configuration for topic '{_topicName}' must define at least one branch or a default branch.");
        }

        RegisterStage(StreamOperatorKind.Branch, async (context, key, value) =>
        {
            var match = Array.Find(definitions, b => b.Predicate(key, value));
            if (match is not null)
            {
                await match.Handler(context, key, value).ConfigureAwait(false);
                return;
            }

            if (defaultHandler is not null)
            {
                await defaultHandler(context, key, value).ConfigureAwait(false);
            }
        }, branches.OutputTopics);
    }

    /// <summary>Materializes the consumed messages into the specified store topic.</summary>
    public void ToTable(string topic)
    {
        var topicName = ResolveTopic(topic);
        Register(StreamOperatorKind.Table, async context =>
        {
            _ = await StoreCurrentMessageAsync(context, topicName).ConfigureAwait(false);
        }, [topic]);
    }

    // Stores the message, decodes key and value once, then runs the stage with a single StreamContext.
    private void RegisterStage(
        StreamOperatorKind kind,
        Func<StreamContext, TKey, TValue, Task> stage,
        IReadOnlyList<string>? outputTopics = null)
    {
        var topicName = _topicName;
        ConsumerDelegate handler = async context =>
        {
            if (!await StoreCurrentMessageAsync(context).ConfigureAwait(false))
            {
                return;
            }

            var key = await DecodeAsync<TKey>(context, context.Key, topicName).ConfigureAwait(false);
            var value = await DecodeAsync<TValue>(context, context.Value, topicName).ConfigureAwait(false);

            await stage(new StreamContext(context), key!, value!).ConfigureAwait(false);
        };

        Register(kind, handler, outputTopics);
    }

    private void Register(
        StreamOperatorKind kind,
        ConsumerDelegate handler,
        IReadOnlyList<string>? outputTopics = null)
    {
        var source = new StreamSourceNode(
            "source-0",
            _topicName,
            typeof(TKey),
            typeof(TValue));
        var terminal = new StreamOperatorNode(
            "operator-0",
            kind,
            [source.Id],
            [new StreamHandlerBinding(source.Id, handler)],
            outputTopics ?? []);
        _topologyCompiler.Register(new StreamTopologyDefinition(
            "pending",
            [source],
            terminal)
        {
            Name = _topologyName
        });
    }

    private static Task<T?> DecodeAsync<T>(KafkaContext context, byte[]? data, string topicName) =>
        StreamSerialization.DeserializeAsync<T>(
            context.RequestServices,
            data,
            topicName,
            context.Headers,
            context.Format,
            context.CancellationToken);

    private string ResolveTopic(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        return _builder.ApplicationServices.GetRequiredService<ITopicNamingConvention>().Apply(topic);
    }

    internal static Task<bool> StoreCurrentMessageAsync(KafkaContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return StoreCurrentMessageAsync(context, context.Topic);
    }

    internal static async Task<bool> StoreCurrentMessageAsync(KafkaContext context, string topicName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);

        if (context.Key is null)
        {
            throw new InvalidOperationException(
                $"Kafka message on topic '{context.Topic}' has no key; stream processing requires keyed messages.");
        }

        var storeFactory = context.RequestServices.GetRequiredService<IKafkaStoreFactory>();
        var store = storeFactory.GetStoreForTask(topicName, context.StreamTaskId);

        if (context.Value is null)
        {
            await store.RemoveAsync(context.Key).ConfigureAwait(false);
            return false;
        }

        await store.AddOrUpdate(context.Key, context.Value).ConfigureAwait(false);
        return true;
    }
}
