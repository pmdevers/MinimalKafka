using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MinimalKafka.Stream;

internal enum WindowEntryKind : byte
{
    Clock,
    Aggregate,
    JoinBuffer
}

// Stores only expose values on enumeration, so every entry carries what is needed to rebuild its key.
internal sealed record WindowEntry(WindowEntryKind Kind, byte[] Key)
{
    public long Start { get; init; }
    public long Offset { get; init; }
    public byte[]? State { get; init; }
    public int Side { get; init; }
    public List<BufferedRecord> Records { get; init; } = [];
}

internal sealed record BufferedRecord(long Time, long Offset, byte[] Value, List<BufferedHeader> Headers);

// Raw bytes, so that duplicate keys, null values and binary values survive replay.
internal sealed record BufferedHeader(string Key, byte[]? Value);

// Stream time per input in Unix milliseconds, and the purge positions.
internal sealed record WindowClock
{
    public WindowEntryKind Kind { get; init; } = WindowEntryKind.Clock;
    public long?[] Times { get; init; } = new long?[2];

    // The last window boundary purged by an aggregate.
    public long Purged { get; set; }

    // A lower bound of the event times buffered per join input.
    public long?[] Oldest { get; init; } = new long?[2];
}

internal static class WindowState
{
    private static readonly byte[] _clockKey = [(byte)WindowEntryKind.Clock];

    internal static readonly long MaximumTime = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    internal static long Milliseconds(TimeSpan duration, string name, bool allowZero)
    {
        if (duration < TimeSpan.Zero
            || (!allowZero && duration == TimeSpan.Zero)
            || duration.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentOutOfRangeException(name, duration,
                $"Must be a {(allowZero ? "non-negative" : "positive")} whole number of milliseconds.");
        }

        return duration.Ticks / TimeSpan.TicksPerMillisecond;
    }

    internal static long EventTime<TKey, TValue>(
        StreamContext context,
        TKey key,
        TValue value,
        Func<StreamContext, TKey, TValue, DateTimeOffset>? extractor)
    {
        long time;
        if (extractor is not null)
        {
            time = extractor(context, key, value).ToUnixTimeMilliseconds();
        }
        else
        {
            var timestamp = context.KafkaContext.Timestamp;
            if (timestamp.Type == Confluent.Kafka.TimestampType.NotAvailable)
            {
                throw new InvalidOperationException(
                    $"Record {context.TopicName}@{context.KafkaContext.Offset} has no Kafka timestamp; supply a timestamp extractor.");
            }

            time = timestamp.UnixTimestampMs;
        }

        // Bounding event time also keeps the window arithmetic far from Int64 overflow.
        return time >= 0 && time <= MaximumTime
            ? time
            : throw new InvalidOperationException(
                $"Record {context.TopicName}@{context.KafkaContext.Offset} has an event time before the Unix epoch or after DateTimeOffset.MaxValue.");
    }

    internal static ITaskKafkaStore GetStore(KafkaContext context) =>
        context.RequestServices.GetRequiredService<IKafkaStoreFactory>()
            .GetStoreForTask(StreamWindowing.StateStoreName, context.StreamTaskId);

    internal static byte[] AggregateKey(long start, ReadOnlySpan<byte> key)
    {
        var result = new byte[1 + sizeof(long) + key.Length];
        result[0] = (byte)WindowEntryKind.Aggregate;
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(1), start);
        key.CopyTo(result.AsSpan(1 + sizeof(long)));
        return result;
    }

    internal static byte[] JoinKey(int side, ReadOnlySpan<byte> key)
    {
        var result = new byte[2 + key.Length];
        result[0] = (byte)WindowEntryKind.JoinBuffer;
        result[1] = (byte)side;
        key.CopyTo(result.AsSpan(2));
        return result;
    }

    internal static async Task<WindowClock> ReadClockAsync(ITaskKafkaStore store) =>
        await store.FindByKeyAsync(_clockKey).ConfigureAwait(false) is { } bytes
            ? JsonSerializer.Deserialize<WindowClock>(bytes)!
            : new WindowClock();

    internal static async Task WriteClockAsync(ITaskKafkaStore store, WindowClock clock) =>
        _ = await store.AddOrUpdate(_clockKey, JsonSerializer.SerializeToUtf8Bytes(clock)).ConfigureAwait(false);

    internal static async Task<WindowEntry?> ReadAsync(ITaskKafkaStore store, byte[] storeKey) =>
        await store.FindByKeyAsync(storeKey).ConfigureAwait(false) is { } bytes
            ? JsonSerializer.Deserialize<WindowEntry>(bytes)
            : null;

    internal static async Task WriteAsync(ITaskKafkaStore store, byte[] storeKey, WindowEntry entry) =>
        _ = await store.AddOrUpdate(storeKey, JsonSerializer.SerializeToUtf8Bytes(entry)).ConfigureAwait(false);

    internal static async Task<List<WindowEntry>> ReadAllAsync(
        ITaskKafkaStore store, WindowEntryKind kind, CancellationToken cancellationToken)
    {
        var entries = new List<WindowEntry>();
        cancellationToken.ThrowIfCancellationRequested();
        await foreach (var bytes in store.GetItems().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.GetProperty(nameof(WindowEntry.Kind)).GetByte() == (byte)kind)
            {
                entries.Add(document.RootElement.Deserialize<WindowEntry>()!);
            }
        }

        return entries;
    }

    internal static void LogLateRecord(KafkaContext context, long eventTime, long streamTime)
    {
        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(WindowState));
        if (logger?.IsEnabled(LogLevel.Debug) == true)
        {
            logger.LogDebug(
                "Dropped late record {Topic}[{Partition}]@{Offset}: event time {EventTime}, stream time {StreamTime}.",
                context.Topic, context.Partition, context.Offset, eventTime, streamTime);
        }
    }
}