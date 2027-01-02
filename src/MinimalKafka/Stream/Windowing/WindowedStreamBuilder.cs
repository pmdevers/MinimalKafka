using System.Text.Json;
using MinimalKafka.Runtime;

namespace MinimalKafka.Stream;

/// <summary>A stream divided into epoch-aligned tumbling event-time windows.</summary>
public sealed class WindowedStreamBuilder<TKey, TValue>
{
    private readonly StreamTopologyCompiler _topologyCompiler;
    private readonly string _topicName;
    private readonly string? _topologyName;
    private readonly long _size;
    private readonly long _grace;
    private readonly Func<StreamContext, TKey, TValue, DateTimeOffset>? _timestamp;

    internal WindowedStreamBuilder(
        StreamTopologyCompiler topologyCompiler,
        (string Topic, string? TopologyName) source,
        TimeSpan size,
        TimeSpan grace,
        Func<StreamContext, TKey, TValue, DateTimeOffset>? timestamp)
    {
        _topologyCompiler = topologyCompiler;
        _topicName = source.Topic;
        _topologyName = source.TopologyName;
        _size = WindowState.Milliseconds(size, nameof(size), allowZero: false);
        _grace = WindowState.Milliseconds(grace, nameof(grace), allowZero: true);
        _timestamp = timestamp;
    }

    /// <summary>
    /// Aggregates the records of each key and window. <typeparamref name="TState"/> is persisted with
    /// System.Text.Json and must round-trip through it.
    /// </summary>
    /// <param name="seed">Creates the initial state of each new window.</param>
    /// <param name="update">Combines the current state and value into the new state.</param>
    public WindowedAggregate<TState> Aggregate<TState>(
        Func<TState> seed,
        Func<TState, TValue, TState> update)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(update);
        return new WindowedAggregate<TState>(this, seed, update);
    }

    /// <summary>Terminal builder for a windowed aggregate.</summary>
    public sealed class WindowedAggregate<TState>
    {
        private readonly WindowedStreamBuilder<TKey, TValue> _window;
        private readonly Func<TState> _seed;
        private readonly Func<TState, TValue, TState> _update;

        internal WindowedAggregate(
            WindowedStreamBuilder<TKey, TValue> window,
            Func<TState> seed,
            Func<TState, TValue, TState> update)
        {
            _window = window;
            _seed = seed;
            _update = update;
        }

        /// <summary>
        /// Registers a processor invoked with the updated aggregate for every accepted record. Results are
        /// incremental; no separate final result is emitted when a window closes.
        /// </summary>
        public void Into(Func<StreamContext, StreamWindow<TKey>, TState, Task> processor)
        {
            ArgumentNullException.ThrowIfNull(processor);
            if (_window._topologyName is null)
            {
                throw new InvalidOperationException("Windowed operators require WithTopologyName to identify their state.");
            }

            var source = new StreamSourceNode("source-0", _window._topicName, typeof(TKey), typeof(TValue));
            _window._topologyCompiler.Register(new StreamTopologyDefinition(
                "pending",
                [source],
                new StreamOperatorNode(
                    "operator-0",
                    StreamOperatorKind.WindowedAggregate,
                    [source.Id],
                    [new StreamHandlerBinding(source.Id, context => ProcessAsync(context, processor))],
                    []))
            {
                Name = _window._topologyName
            });
        }

        private async Task ProcessAsync(
            KafkaContext context,
            Func<StreamContext, StreamWindow<TKey>, TState, Task> processor)
        {
            if (context.Key is null)
            {
                throw new InvalidOperationException(
                    $"Kafka message on topic '{context.Topic}' has no key; stream processing requires keyed messages.");
            }

            if (context.Value is null)
            {
                return;
            }

            var key = await StreamSerialization.DeserializeAsync<TKey>(
                context.RequestServices, context.Key, _window._topicName, context.Headers,
                context.Format, context.CancellationToken).ConfigureAwait(false);
            var value = await StreamSerialization.DeserializeAsync<TValue>(
                context.RequestServices, context.Value, _window._topicName, context.Headers,
                context.Format, context.CancellationToken).ConfigureAwait(false);
            if (value is null)
            {
                return;
            }

            // Copied before the extractor and processor run, so that neither can alter the stored key.
            byte[] keyBytes = [.. context.Key];
            var streamContext = new StreamContext(context);
            var time = WindowState.EventTime(streamContext, key!, value, _window._timestamp);
            var start = time - (time % _window._size);
            var store = WindowState.GetStore(context);
            var clock = await WindowState.ReadClockAsync(store).ConfigureAwait(false);
            var streamTime = Math.Max(clock.Times[0] ?? time, time);
            if (start + _window._size <= streamTime - _window._grace)
            {
                WindowState.LogLateRecord(context, time, streamTime);
                return;
            }

            if (start + _window._size > WindowState.MaximumTime)
            {
                throw new InvalidOperationException(
                    $"Record {context.Topic}@{context.Offset} belongs to a window that ends after DateTimeOffset.MaxValue.");
            }

            var storeKey = WindowState.AggregateKey(start, keyBytes);
            var entry = await WindowState.ReadAsync(store, storeKey).ConfigureAwait(false);
            var state = entry is null ? _seed() : JsonSerializer.Deserialize<TState>(entry.State!)!;
            // A retried or redelivered record that is already included must not be counted twice.
            if (entry?.Offset != context.Offset)
            {
                state = _update(state, value);
            }

            // Serialize before the processor runs so that it cannot alter the persisted aggregate.
            var updated = new WindowEntry(WindowEntryKind.Aggregate, keyBytes)
            {
                Start = start,
                Offset = context.Offset,
                State = JsonSerializer.SerializeToUtf8Bytes(state)
            };
            var window = new StreamWindow<TKey>(
                key!,
                DateTimeOffset.FromUnixTimeMilliseconds(start),
                DateTimeOffset.FromUnixTimeMilliseconds(start + _window._size));
            await processor(streamContext, window, state).ConfigureAwait(false);

            // State is written only after the processor succeeds, so a failed record leaves no trace.
            await WindowState.WriteAsync(store, storeKey, updated).ConfigureAwait(false);
            clock.Times[0] = streamTime;
            await PurgeAsync(store, clock, streamTime - _window._grace, context.CancellationToken).ConfigureAwait(false);
            await WindowState.WriteClockAsync(store, clock).ConfigureAwait(false);
        }

        // Windows only close on multiples of the size, so one scan per crossed boundary is exact.
        private async Task PurgeAsync(
            ITaskKafkaStore store, WindowClock clock, long watermark, CancellationToken cancellationToken)
        {
            var bucket = watermark / _window._size;
            if (watermark < 0 || bucket <= clock.Purged)
            {
                return;
            }

            foreach (var entry in await WindowState.ReadAllAsync(store, WindowEntryKind.Aggregate, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Start + _window._size <= watermark)
                {
                    await store.RemoveAsync(WindowState.AggregateKey(entry.Start, entry.Key)).ConfigureAwait(false);
                }
            }

            clock.Purged = bucket;
        }
    }
}