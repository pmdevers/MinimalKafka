using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>Configures the event topic and state output of a mapped aggregate projector.</summary>
/// <remarks>The inherited topic methods return a <see cref="TopicBuilder"/>, so call
/// <see cref="WithTransform{TState, TOutput}(Func{TState, TOutput})"/> before them when chaining.</remarks>
public sealed class ProjectorBuilder : TopicBuilder
{
    private readonly Type _keyType;
    private readonly Type _stateType;
    private readonly string _stateTopic;
    private readonly AggregateOutboxRegistry _registry;

    internal ProjectorBuilder(
        TopicRegistration registration, Type keyType, Type stateType, string stateTopic, IServiceProvider services)
        : base(registration)
    {
        _keyType = keyType;
        _stateType = stateType;
        _stateTopic = stateTopic;
        _registry = services.GetRequiredService<AggregateOutboxRegistry>();
    }

    /// <summary>Maps the aggregate state to another object before it is published to the state topic.</summary>
    /// <remarks>The store keeps the unmapped state. The transform runs when the outbox message is published and can
    /// run more than once, so it should be free of side effects. If it throws or returns <see langword="null"/>,
    /// publishing is retried and later messages of the same store wait. It applies to every message with this key
    /// and state type published to the same Kafka topic as the state topic, after topic naming is applied. Call this
    /// before the application starts.</remarks>
    /// <typeparam name="TState">The aggregate state type of the mapped projector.</typeparam>
    /// <typeparam name="TOutput">The type published to the state topic.</typeparam>
    /// <param name="transform">Creates the published value from the aggregate state.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="TState"/> differs from the projector's state
    /// type, or the state topic already has a transform.</exception>
    public ProjectorBuilder WithTransform<TState, TOutput>(Func<TState, TOutput> transform)
        where TState : notnull
        where TOutput : notnull
    {
        ArgumentNullException.ThrowIfNull(transform);
        if (_stateType != typeof(TState))
        {
            throw new InvalidOperationException(
                $"The transform expects state '{typeof(TState)}', but the projector's state is '{_stateType}'.");
        }

        _registry.AddTransform(_keyType, _stateTopic, transform);
        return this;
    }
}
