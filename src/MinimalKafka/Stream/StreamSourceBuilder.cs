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
    private readonly TopicRegistry _registry;
    private readonly string _topicName;

    internal StreamSourceBuilder(IApplicationBuilder builder, TopicRegistry registry, string topicName)
    {
        _builder = builder;
        _registry = registry;
        _topicName = topicName;
    }

    /// <summary>The physical Kafka topic mapped by this stream.</summary>
    public string TopicName => _topicName;

    /// <summary>Creates a key-based join against another topic.</summary>
    public StreamJoinBuilder<TKey, TValue, TOtherKey, TOtherValue> Join<TOtherKey, TOtherValue>(string topic) =>
        new(_builder, _registry, _topicName, ResolveTopic(topic), innerJoin: false);

    /// <summary>Creates an inner key-based join against another topic.</summary>
    public StreamJoinBuilder<TKey, TValue, TOtherKey, TOtherValue> InnerJoin<TOtherKey, TOtherValue>(string topic) =>
        new(_builder, _registry, _topicName, ResolveTopic(topic), innerJoin: true);

    /// <summary>Registers a terminal processor for the stream.</summary>
    public void Into(Func<StreamContext, TKey, TValue, Task> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        RegisterStage(processor);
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

        RegisterStage(async (context, key, value) =>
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
        });
    }

    /// <summary>Materializes the consumed messages into the specified store topic.</summary>
    public void ToTable(string topic)
    {
        var topicName = ResolveTopic(topic);
        Register(context => StoreCurrentMessageAsync(context, topicName));
    }

    // Stores the message, decodes key and value once, then runs the stage with a single StreamContext.
    private void RegisterStage(Func<StreamContext, TKey, TValue, Task> stage)
    {
        var topicName = _topicName;
        Func<KafkaContext, Task> handler = async context =>
        {
            await StoreCurrentMessageAsync(context).ConfigureAwait(false);

            var key = await DecodeAsync<TKey>(context, context.Key, topicName).ConfigureAwait(false);
            var value = await DecodeAsync<TValue>(context, context.Value, topicName).ConfigureAwait(false);

            await stage(new StreamContext(context), key!, value!).ConfigureAwait(false);
        };

        _registry.Add(topicName, handler);
    }

    private void Register(Func<KafkaContext, Task> handler)
    {
        _registry.Add(_topicName, handler);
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

    internal static Task StoreCurrentMessageAsync(KafkaContext context)
    {
        return StoreCurrentMessageAsync(context, context.Topic);
    }

    internal static async Task StoreCurrentMessageAsync(KafkaContext context, string topicName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);

        if (context.Key is null || context.Value is null)
        {
            return;
        }

        var storeFactory = context.RequestServices.GetRequiredService<IKafkaStoreFactory>();
        var store = storeFactory.GetStore(topicName);
        await store.AddOrUpdate(context.Key, context.Value).ConfigureAwait(false);
    }
}
