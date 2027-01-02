using System.Collections.Concurrent;

namespace MinimalKafka.Runtime;

/// <summary>
/// Represents the registration details for a topic consumer, including the topic name, handler delegate, optional
/// message format, and middleware pipeline.
/// </summary>
/// <remarks>Use this type to configure how a topic is consumed, including optional middleware components resolved
/// from an <see cref="IServiceProvider"/>.</remarks>
/// <param name="topic">The topic name to associate with the consumer registration.</param>
/// <param name="handler">The delegate that handles messages published to the topic.</param>
public sealed class TopicRegistration(string topic, ConsumerDelegate handler)
{
    /// <summary>
    /// Gets the topic associated with the current instance.
    /// </summary>
    public string Topic { get; } = topic;
    /// <summary>
    /// Gets or sets the delegate that handles consumed messages.
    /// </summary>
    public ConsumerDelegate Handler { get; set; } = handler;
    internal ConsumerDelegate? NonStreamHandler { get; set; } = handler;
    /// <summary>
    /// Gets or sets the format string.
    /// </summary>
    public string? Format { get; set; }

    internal bool UsesKafkaTransactions { get; set; }
    /// <summary>
    /// Gets the list of middleware components associated with the current instance.
    /// </summary>
    public List<Func<IServiceProvider, Middleware.IConsumerMiddleware>> Middleware { get; } = [];
}

/// <summary>
/// Represents a registry for topics.
/// </summary>
public interface ITopicRegistry
{
    /// <summary>
    /// Gets the list of registered topics.
    /// </summary>
    /// <returns></returns>
    string[] GetTopics();
}

internal sealed class TopicRegistry : ITopicRegistry
{
    private readonly ConcurrentDictionary<string, TopicRegistration> _topics = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, TopicRegistration> Topics => _topics;

    public TopicRegistration Add(string topic, Delegate handler) =>
        Add(topic, handler, useKafkaTransactions: false);

    public TopicRegistration Add(string topic, Delegate handler, bool useKafkaTransactions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(handler);
        var newHandler = HandlerAdapter.Create(handler);
        var newRegistration = new TopicRegistration(topic, newHandler)
        {
            UsesKafkaTransactions = useKafkaTransactions,
            NonStreamHandler = useKafkaTransactions ? null : newHandler
        };

        if (!_topics.TryAdd(topic, newRegistration))
        {
            var existingRegistration = _topics[topic];
            var existingHandler = existingRegistration.Handler;
            existingRegistration.UsesKafkaTransactions |= useKafkaTransactions;
            if (!useKafkaTransactions)
            {
                var existingNonStreamHandler = existingRegistration.NonStreamHandler;
                existingRegistration.NonStreamHandler = existingNonStreamHandler is null
                    ? newHandler
                    : Combine(existingNonStreamHandler, newHandler);
            }

            existingRegistration.Handler = Combine(existingHandler, newHandler);
        }

        return _topics[topic];
    }

    internal TopicRegistration AddStreamSource(string topic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        var registration = _topics.GetOrAdd(topic, static name =>
            new TopicRegistration(name, static _ => Task.CompletedTask)
            {
                NonStreamHandler = null
            });
        registration.UsesKafkaTransactions = true;
        return registration;
    }

    public string[] GetTopics()
        => [.. _topics.Keys];

    private static ConsumerDelegate Combine(ConsumerDelegate first, ConsumerDelegate second) =>
        async context =>
        {
            var firstTask = first(context);
            var secondTask = second(context);
            await Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);
        };
}