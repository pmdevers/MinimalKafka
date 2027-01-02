using MinimalKafka.Runtime;

namespace MinimalKafka.Stream;

/// <summary>A key join of records whose event times are within a bounded interval of each other.</summary>
public sealed class IntervalJoinBuilder<TKey, TValue, TOtherKey, TOtherValue>
{
    private readonly TopicRegistry _registry;
    private readonly StreamTopologyCompiler _topologyCompiler;
    private readonly (string Left, string Right, string? TopologyName) _source;
    private readonly long _interval;
    private readonly long _grace;
    private readonly Func<StreamContext, TKey, TValue, DateTimeOffset>? _leftTimestamp;
    private readonly Func<StreamContext, TKey, TOtherValue, DateTimeOffset>? _rightTimestamp;

    internal IntervalJoinBuilder(
        TopicRegistry registry,
        StreamTopologyCompiler topologyCompiler,
        (string Left, string Right, string? TopologyName) source,
        (TimeSpan Interval, TimeSpan Grace) bounds,
        (Func<StreamContext, TKey, TValue, DateTimeOffset>? Left,
            Func<StreamContext, TKey, TOtherValue, DateTimeOffset>? Right) timestamps)
    {
        _registry = registry;
        _topologyCompiler = topologyCompiler;
        _source = source;
        _interval = WindowState.Milliseconds(bounds.Interval, "interval", allowZero: true);
        _grace = WindowState.Milliseconds(bounds.Grace, "grace", allowZero: true);
        _leftTimestamp = timestamps.Left;
        _rightTimestamp = timestamps.Right;
    }

    /// <summary>Registers a processor invoked once for every matching pair of records.</summary>
    public void Into(Func<StreamContext, TKey, (TValue Item1, TOtherValue Item2), Task> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        if (typeof(TKey) != typeof(TOtherKey))
        {
            throw new InvalidOperationException(
                $"Interval joins require both topics to use the same key type, but '{_source.Left}' uses '{typeof(TKey).FullName}' and '{_source.Right}' uses '{typeof(TOtherKey).FullName}'.");
        }
        if (_source.Left == _source.Right)
        {
            throw new InvalidOperationException("Interval joins of a topic with itself are not supported.");
        }

        var left = new StreamSourceNode("source-0", _source.Left, typeof(TKey), typeof(TValue));
        var right = new StreamSourceNode("source-1", _source.Right, typeof(TOtherKey), typeof(TOtherValue));
        _topologyCompiler.Register(new StreamTopologyDefinition(
            "pending",
            [left, right],
            new StreamOperatorNode(
                "operator-0",
                StreamOperatorKind.IntervalJoin,
                [left.Id, right.Id],
                [
                    new StreamHandlerBinding(left.Id, context => ProcessLeftAsync(context, processor)),
                    new StreamHandlerBinding(right.Id, context => ProcessRightAsync(context, processor))
                ],
                []))
        {
            Name = _source.TopologyName
        });
    }

    /// <summary>Registers a processor that receives only the values of every matching pair.</summary>
    public void Into(Func<StreamContext, (TValue Item1, TOtherValue Item2), Task> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        Into((context, _, values) => processor(context, values));
    }

    private Task ProcessLeftAsync(
        KafkaContext context,
        Func<StreamContext, TKey, (TValue Item1, TOtherValue Item2), Task> processor) =>
        ProcessAsync(context, 0, _leftTimestamp, async (streamContext, key, value, match) =>
        {
            var other = await DecodeAsync<TOtherValue>(context, match, _source.Right).ConfigureAwait(false);
            if (other is not null)
            {
                await processor(streamContext, key, (value, other)).ConfigureAwait(false);
            }
        });

    private Task ProcessRightAsync(
        KafkaContext context,
        Func<StreamContext, TKey, (TValue Item1, TOtherValue Item2), Task> processor) =>
        ProcessAsync(context, 1, _rightTimestamp, async (streamContext, key, value, match) =>
        {
            var other = await DecodeAsync<TValue>(context, match, _source.Left).ConfigureAwait(false);
            if (other is not null)
            {
                await processor(streamContext, key, (other, value)).ConfigureAwait(false);
            }
        });

    // Lateness is judged per input, because the inputs of a task are not consumed in timestamp order.
    private async Task ProcessAsync<TCurrent>(
        KafkaContext context,
        int side,
        Func<StreamContext, TKey, TCurrent, DateTimeOffset>? timestamp,
        Func<StreamContext, TKey, TCurrent, BufferedRecord, Task> emit)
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

        // The stored record is the one consumed: serializers, extractors and processors can alter the context.
        byte[] keyBytes = [.. context.Key];
        byte[] valueBytes = [.. context.Value];
        var headers = context.Headers.AsConfluentHeaders()
            .Select(header => new BufferedHeader(header.Key, header.GetValueBytes()?.ToArray()))
            .ToList();
        var key = await StreamSerialization.DeserializeAsync<TKey>(
            context.RequestServices, context.Key, context.Topic, context.Headers,
            context.Format, context.CancellationToken).ConfigureAwait(false);
        var value = await StreamSerialization.DeserializeAsync<TCurrent>(
            context.RequestServices, context.Value, context.Topic, context.Headers,
            context.Format, context.CancellationToken).ConfigureAwait(false);
        if (value is null)
        {
            return;
        }

        var streamContext = new StreamContext(context);
        var time = WindowState.EventTime(streamContext, key!, value, timestamp);
        var store = WindowState.GetStore(context);
        var clock = await WindowState.ReadClockAsync(store).ConfigureAwait(false);
        var sideTime = Math.Max(clock.Times[side] ?? time, time);
        if (time < sideTime - _grace)
        {
            WindowState.LogLateRecord(context, time, sideTime);
            return;
        }

        var otherSide = 1 - side;
        var other = await WindowState.ReadAsync(store, WindowState.JoinKey(otherSide, keyBytes)).ConfigureAwait(false);
        var matches = other?.Records
            .Where(record => Math.Abs(record.Time - time) <= _interval)
            .OrderBy(record => record.Time)
            .ThenBy(record => record.Offset);
        foreach (var match in matches ?? Enumerable.Empty<BufferedRecord>())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            await emit(streamContext, key!, value, match).ConfigureAwait(false);
        }

        clock.Times[side] = sideTime;
        var buffer = !IsExpired(time, clock.Times[otherSide]);
        if (buffer)
        {
            clock.Oldest[side] = Math.Min(clock.Oldest[side] ?? time, time);
        }

        // Written first, so that an interrupted record never leaves state the purge does not know about.
        await WindowState.WriteClockAsync(store, clock).ConfigureAwait(false);
        if (buffer)
        {
            await BufferAsync(store, side, keyBytes, new BufferedRecord(time, context.Offset, valueBytes, headers))
                .ConfigureAwait(false);
        }

        await PurgeAsync(store, clock, context.CancellationToken).ConfigureAwait(false);
    }

    // No record the other input can still accept is able to match an expired one.
    private bool IsExpired(long time, long? otherTime) => otherTime is { } other && time + _interval < other - _grace;

    private static async Task BufferAsync(ITaskKafkaStore store, int side, byte[] key, BufferedRecord record)
    {
        var storeKey = WindowState.JoinKey(side, key);
        var entry = await WindowState.ReadAsync(store, storeKey).ConfigureAwait(false)
            ?? new WindowEntry(WindowEntryKind.JoinBuffer, key) { Side = side };
        entry.Records.RemoveAll(existing => existing.Offset == record.Offset);
        entry.Records.Add(record);
        await WindowState.WriteAsync(store, storeKey, entry).ConfigureAwait(false);
    }

    // Runs on the event that moves stream time past the expiry of the oldest buffered record of an input.
    private async Task PurgeAsync(ITaskKafkaStore store, WindowClock clock, CancellationToken cancellationToken)
    {
        bool HasExpired(int side) => clock.Oldest[side] is { } oldest && IsExpired(oldest, clock.Times[1 - side]);
        if (!HasExpired(0) && !HasExpired(1))
        {
            return;
        }

        var oldestRemaining = new long?[2];
        foreach (var entry in await WindowState.ReadAllAsync(store, WindowEntryKind.JoinBuffer, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removed = entry.Records.RemoveAll(record => IsExpired(record.Time, clock.Times[1 - entry.Side]));
            if (entry.Records.Count > 0)
            {
                var oldest = entry.Records.Min(record => record.Time);
                oldestRemaining[entry.Side] = Math.Min(oldestRemaining[entry.Side] ?? oldest, oldest);
            }

            if (removed == 0)
            {
                continue;
            }

            var storeKey = WindowState.JoinKey(entry.Side, entry.Key);
            if (entry.Records.Count == 0)
            {
                await store.RemoveAsync(storeKey).ConfigureAwait(false);
            }
            else
            {
                await WindowState.WriteAsync(store, storeKey, entry).ConfigureAwait(false);
            }
        }

        oldestRemaining.CopyTo(clock.Oldest, 0);
        await WindowState.WriteClockAsync(store, clock).ConfigureAwait(false);
    }

    private Task<T?> DecodeAsync<T>(KafkaContext context, BufferedRecord record, string topic)
    {
        var headers = new Confluent.Kafka.Headers();
        foreach (var header in record.Headers)
        {
            headers.Add(header.Key, header.Value);
        }

        return StreamSerialization.DeserializeAsync<T>(
            context.RequestServices,
            record.Value,
            topic,
            new KafkaHeaders(headers),
            _registry.Topics.TryGetValue(topic, out var registration) ? registration.Format : null,
            context.CancellationToken);
    }
}