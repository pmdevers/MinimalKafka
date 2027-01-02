using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;

namespace MinimalKafka.Stream;

/// <summary>
/// Fluent builder for joining two stream sources.
/// </summary>
public sealed class StreamJoinBuilder<TKey, TValue, TOtherKey, TOtherValue>
{
    private readonly TopicRegistry _registry;
    private readonly StreamTopologyCompiler _topologyCompiler;
    private readonly string _leftTopicName;
    private readonly string _rightTopicName;
    private readonly bool _innerJoin;
    private readonly string? _topologyName;

    internal StreamJoinBuilder(
        IApplicationBuilder builder,
        TopicRegistry registry,
        StreamTopologyCompiler topologyCompiler,
        string leftTopicName,
        string rightTopicName,
        bool innerJoin,
        string? topologyName)
    {
        _ = builder;
        _registry = registry;
        _topologyCompiler = topologyCompiler;
        _leftTopicName = leftTopicName;
        _rightTopicName = rightTopicName;
        _innerJoin = innerJoin;
        _topologyName = topologyName;
    }

    /// <summary>Uses the Kafka message key as the join condition.</summary>
    public KeyJoinedStreamBuilder OnKey() =>
        new(_registry, _topologyCompiler, _leftTopicName, _rightTopicName, _innerJoin, _topologyName);

    /// <summary>Uses a value predicate as the join condition.</summary>
    public PredicateJoinedStreamBuilder On(Func<TValue, TOtherValue, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return new PredicateJoinedStreamBuilder(
            _registry,
            _topologyCompiler,
            _leftTopicName,
            _rightTopicName,
            _innerJoin,
            predicate,
            _topologyName);
    }

    /// <summary>
    /// Terminal builder for a key-based join.
    /// </summary>
    public sealed class KeyJoinedStreamBuilder
    {
        private readonly TopicRegistry _registry;
        private readonly StreamTopologyCompiler _topologyCompiler;
        private readonly string _leftTopicName;
        private readonly string _rightTopicName;
        private readonly bool _innerJoin;
        private readonly string? _topologyName;

        internal KeyJoinedStreamBuilder(
            TopicRegistry registry,
            StreamTopologyCompiler topologyCompiler,
            string leftTopicName,
            string rightTopicName,
            bool innerJoin,
            string? topologyName)
        {
            _registry = registry;
            _topologyCompiler = topologyCompiler;
            _leftTopicName = leftTopicName;
            _rightTopicName = rightTopicName;
            _innerJoin = innerJoin;
            _topologyName = topologyName;
        }

        /// <summary>
        /// Joins every pair of records with the same key whose event times differ by at most
        /// <paramref name="interval"/>. A windowed join has inner semantics for both Join and InnerJoin.
        /// </summary>
        /// <param name="interval">The maximum inclusive event-time difference.</param>
        /// <param name="grace">How far a record may trail the stream time of its own input.</param>
        /// <param name="leftTimestamp">Extracts left event time; defaults to the Kafka record timestamp.</param>
        /// <param name="rightTimestamp">Extracts right event time; defaults to the Kafka record timestamp.</param>
        public IntervalJoinBuilder<TKey, TValue, TOtherKey, TOtherValue> Within(
            TimeSpan interval,
            TimeSpan grace = default,
            Func<StreamContext, TKey, TValue, DateTimeOffset>? leftTimestamp = null,
            Func<StreamContext, TKey, TOtherValue, DateTimeOffset>? rightTimestamp = null) =>
            new(_registry, _topologyCompiler, (_leftTopicName, _rightTopicName, _topologyName),
                (interval, grace), (leftTimestamp, rightTimestamp));

        /// <summary>Registers a join processor that receives the left key and both joined values.</summary>
        public void Into(Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            ArgumentNullException.ThrowIfNull(processor);
            Register(async (streamContext, key, values) => await processor(streamContext, key, values).ConfigureAwait(false));
        }

        /// <summary>Registers a join processor that receives only the joined values.</summary>
        public void Into(Func<StreamContext, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            ArgumentNullException.ThrowIfNull(processor);
            Register(async (streamContext, _, values) => await processor(streamContext, values).ConfigureAwait(false));
        }

        private void Register(Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            var leftSource = new StreamSourceNode(
                "source-0",
                _leftTopicName,
                typeof(TKey),
                typeof(TValue));
            var rightSource = new StreamSourceNode(
                "source-1",
                _rightTopicName,
                typeof(TOtherKey),
                typeof(TOtherValue));

            ConsumerDelegate leftHandler = async context =>
            {
                if (!await StreamSourceBuilder<TKey, TValue>.StoreCurrentMessageAsync(context).ConfigureAwait(false))
                {
                    return;
                }
                await InvokeProcessorAsync(
                    context,
                    currentTopic: _leftTopicName,
                    otherTopic: _rightTopicName,
                    useLeftCurrentValue: true,
                    processor).ConfigureAwait(false);
            };

            ConsumerDelegate rightHandler = async context =>
            {
                if (!await StreamSourceBuilder<TKey, TValue>.StoreCurrentMessageAsync(context).ConfigureAwait(false))
                {
                    return;
                }
                await InvokeProcessorAsync(
                    context,
                    currentTopic: _rightTopicName,
                    otherTopic: _leftTopicName,
                    useLeftCurrentValue: false,
                    processor).ConfigureAwait(false);
            };

            _topologyCompiler.Register(new StreamTopologyDefinition(
                "pending",
                [leftSource, rightSource],
                new StreamOperatorNode(
                    "operator-0",
                    StreamOperatorKind.KeyJoin,
                    [leftSource.Id, rightSource.Id],
                    [
                        new StreamHandlerBinding(leftSource.Id, leftHandler),
                        new StreamHandlerBinding(rightSource.Id, rightHandler)
                    ],
                    []))
            {
                Name = _topologyName
            });
        }

        private async Task InvokeProcessorAsync(
            KafkaContext context,
            string currentTopic,
            string otherTopic,
            bool useLeftCurrentValue,
            Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            if (!useLeftCurrentValue)
            {
                _ = await StreamSerialization.DeserializeAsync<TOtherKey>(
                    context.RequestServices,
                    context.Key,
                    currentTopic,
                    context.Headers,
                    ResolveFormat(currentTopic),
                    context.CancellationToken).ConfigureAwait(false);
            }

            var storeFactory = context.RequestServices.GetRequiredService<IKafkaStoreFactory>();
            var otherStore = storeFactory.GetStoreForTask(otherTopic, context.StreamTaskId);
            var otherValueBytes = context.Key is null
                ? null
                : await otherStore.FindByKeyAsync(context.Key).ConfigureAwait(false);

            var leftValueBytes = useLeftCurrentValue
                ? context.Value
                : otherValueBytes;
            var rightValueBytes = useLeftCurrentValue
                ? otherValueBytes
                : context.Value;

            var leftValue = await StreamSerialization.DeserializeAsync<TValue>(
                context.RequestServices,
                leftValueBytes,
                _leftTopicName,
                [],
                ResolveFormat(_leftTopicName),
                context.CancellationToken).ConfigureAwait(false);

            var rightValue = await StreamSerialization.DeserializeAsync<TOtherValue>(
                context.RequestServices,
                rightValueBytes,
                _rightTopicName,
                [],
                ResolveFormat(_rightTopicName),
                context.CancellationToken).ConfigureAwait(false);

            if (_innerJoin && (leftValue is null || rightValue is null))
            {
                return;
            }

            var key = await StreamSerialization.DeserializeAsync<TKey>(
                context.RequestServices,
                context.Key,
                currentTopic,
                context.Headers,
                ResolveFormat(currentTopic),
                context.CancellationToken).ConfigureAwait(false);

            var joinedValues = (Item1: leftValue, Item2: rightValue);
            await processor(new StreamContext(context), key!, joinedValues).ConfigureAwait(false);
        }

        private string? ResolveFormat(string topicName)
        {
            return _registry.Topics.TryGetValue(topicName, out var registration)
                ? registration.Format
                : null;
        }
    }

    /// <summary>
    /// Terminal builder for a predicate-based join.
    /// </summary>
    public sealed class PredicateJoinedStreamBuilder
    {
        private readonly TopicRegistry _registry;
        private readonly StreamTopologyCompiler _topologyCompiler;
        private readonly string _leftTopicName;
        private readonly string _rightTopicName;
        private readonly bool _innerJoin;
        private readonly Func<TValue, TOtherValue, bool> _predicate;
        private readonly string? _topologyName;

        internal PredicateJoinedStreamBuilder(
            TopicRegistry registry,
            StreamTopologyCompiler topologyCompiler,
            string leftTopicName,
            string rightTopicName,
            bool innerJoin,
            Func<TValue, TOtherValue, bool> predicate,
            string? topologyName)
        {
            _registry = registry;
            _topologyCompiler = topologyCompiler;
            _leftTopicName = leftTopicName;
            _rightTopicName = rightTopicName;
            _innerJoin = innerJoin;
            _predicate = predicate;
            _topologyName = topologyName;
        }

        /// <summary>Registers a join processor that receives the left key and both joined values.</summary>
        public void Into(Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            ArgumentNullException.ThrowIfNull(processor);
            EnsureKeyTypesMatch();
            Register(true, async (streamContext, key, values) => await processor(streamContext, key, values).ConfigureAwait(false));
        }

        /// <summary>Registers a join processor that receives only the joined values.</summary>
        public void Into(Func<StreamContext, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            ArgumentNullException.ThrowIfNull(processor);
            Register(false, async (streamContext, _, values) => await processor(streamContext, values).ConfigureAwait(false));
        }

        private void EnsureKeyTypesMatch()
        {
            if (typeof(TKey) != typeof(TOtherKey))
            {
                throw new InvalidOperationException(
                    $"Predicate join overload with a key parameter requires both topics to use the same key type, but '{_leftTopicName}' uses '{typeof(TKey).FullName}' and '{_rightTopicName}' uses '{typeof(TOtherKey).FullName}'.");
            }
        }

        private void Register(bool passKey, Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            var leftSource = new StreamSourceNode(
                "source-0",
                _leftTopicName,
                typeof(TKey),
                typeof(TValue));
            var rightSource = new StreamSourceNode(
                "source-1",
                _rightTopicName,
                typeof(TOtherKey),
                typeof(TOtherValue));

            ConsumerDelegate leftHandler = async context =>
            {
                if (!await StreamSourceBuilder<TKey, TValue>.StoreCurrentMessageAsync(context).ConfigureAwait(false))
                {
                    return;
                }
                await InvokeProcessorAsync(
                    context,
                    currentTopic: _leftTopicName,
                    otherTopic: _rightTopicName,
                    useLeftCurrentValue: true,
                    passKey,
                    processor).ConfigureAwait(false);
            };

            ConsumerDelegate rightHandler = async context =>
            {
                if (!await StreamSourceBuilder<TKey, TValue>.StoreCurrentMessageAsync(context).ConfigureAwait(false))
                {
                    return;
                }
                await InvokeProcessorAsync(
                    context,
                    currentTopic: _rightTopicName,
                    otherTopic: _leftTopicName,
                    useLeftCurrentValue: false,
                    passKey,
                    processor).ConfigureAwait(false);
            };

            _topologyCompiler.Register(new StreamTopologyDefinition(
                "pending",
                [leftSource, rightSource],
                new StreamOperatorNode(
                    "operator-0",
                    StreamOperatorKind.PredicateJoin,
                    [leftSource.Id, rightSource.Id],
                    [
                        new StreamHandlerBinding(leftSource.Id, leftHandler),
                        new StreamHandlerBinding(rightSource.Id, rightHandler)
                    ],
                    []))
            {
                Name = _topologyName
            });
        }

        private async Task InvokeProcessorAsync(
            KafkaContext context,
            string currentTopic,
            string otherTopic,
            bool useLeftCurrentValue,
            bool passKey,
            Func<StreamContext, TKey, (TValue? Item1, TOtherValue? Item2), Task> processor)
        {
            var key = passKey
                ? await StreamSerialization.DeserializeAsync<TKey>(
                    context.RequestServices,
                    context.Key,
                    currentTopic,
                    context.Headers,
                    ResolveFormat(currentTopic),
                    context.CancellationToken).ConfigureAwait(false)
                : default;

            var currentLeftValue = useLeftCurrentValue
                ? await StreamSerialization.DeserializeAsync<TValue>(
                    context.RequestServices,
                    context.Value,
                    _leftTopicName,
                    context.Headers,
                    ResolveFormat(_leftTopicName),
                    context.CancellationToken).ConfigureAwait(false)
                : default;

            var currentRightValue = useLeftCurrentValue
                ? default
                : await StreamSerialization.DeserializeAsync<TOtherValue>(
                    context.RequestServices,
                    context.Value,
                    _rightTopicName,
                    context.Headers,
                    ResolveFormat(_rightTopicName),
                    context.CancellationToken).ConfigureAwait(false);

            var storeFactory = context.RequestServices.GetRequiredService<IKafkaStoreFactory>();
            var otherStore = storeFactory.GetStoreForTask(otherTopic, context.StreamTaskId);
            var streamContext = new StreamContext(context);
            var hasMatch = false;

            await foreach (var otherValueBytes in otherStore.GetItems())
            {
                if (useLeftCurrentValue)
                {
                    var otherRightValue = await StreamSerialization.DeserializeAsync<TOtherValue>(
                        context.RequestServices,
                        otherValueBytes,
                        _rightTopicName,
                        [],
                        ResolveFormat(_rightTopicName),
                        context.CancellationToken).ConfigureAwait(false);

                    if (currentLeftValue is null || otherRightValue is null || !_predicate(currentLeftValue, otherRightValue))
                    {
                        continue;
                    }

                    hasMatch = true;
                    await processor(streamContext, key!, (currentLeftValue, otherRightValue)).ConfigureAwait(false);
                    continue;
                }

                var otherLeftValue = await StreamSerialization.DeserializeAsync<TValue>(
                    context.RequestServices,
                    otherValueBytes,
                    _leftTopicName,
                    [],
                    ResolveFormat(_leftTopicName),
                    context.CancellationToken).ConfigureAwait(false);

                if (otherLeftValue is null || currentRightValue is null || !_predicate(otherLeftValue, currentRightValue))
                {
                    continue;
                }

                hasMatch = true;
                await processor(streamContext, key!, (otherLeftValue, currentRightValue)).ConfigureAwait(false);
            }

            if (hasMatch || _innerJoin)
            {
                return;
            }

            var joinedValues = useLeftCurrentValue
                ? (Item1: currentLeftValue, Item2: default(TOtherValue))
                : (Item1: default, Item2: currentRightValue);

            await processor(streamContext, key!, joinedValues).ConfigureAwait(false);
        }

        private string? ResolveFormat(string topicName)
        {
            return _registry.Topics.TryGetValue(topicName, out var registration)
                ? registration.Format
                : null;
        }
    }
}
