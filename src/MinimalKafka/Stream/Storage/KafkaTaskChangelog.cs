using System.Diagnostics;
using System.Runtime.CompilerServices;
using Confluent.Kafka;

namespace MinimalKafka.Stream;

// The caller owns topic provisioning, task identity, partition ownership and producer transaction.
internal static class KafkaTaskChangelog
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    internal static async Task ProduceAsync(
        IProducer<byte[], byte[]> producer,
        TopicPartition partition,
        byte[] key,
        byte[]? value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.Partition.Value);
        await producer.ProduceAsync(partition, new Message<byte[], byte[]> { Key = key, Value = value! },
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RestoreAsync(
        KafkaOptions options,
        ITaskKafkaStore store,
        TopicPartition partition,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentOutOfRangeException.ThrowIfNegative(partition.Partition.Value);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var config = CreateReplayConsumerConfig(options);
        // ListOffsets uses the isolation level: read-uncommitted is needed to include
        // in-flight transactions in the target rather than silently stopping at the LSO.
        config.IsolationLevel = IsolationLevel.ReadUncommitted;
        using var watermarkConsumer = new ConsumerBuilder<byte[], byte[]>(config)
            .SetKeyDeserializer(Deserializers.ByteArray)
            .SetValueDeserializer(Deserializers.ByteArray)
            .Build();

        var clock = Stopwatch.StartNew();
        var watermarks = watermarkConsumer.QueryWatermarkOffsets(partition, timeout);
        cancellationToken.ThrowIfCancellationRequested();
        // Without a verified checkpoint, a nonzero log start could hide lost state.
        if (watermarks.Low.Value != 0)
        {
            throw new InvalidOperationException(
                $"Changelog {partition} starts at {watermarks.Low.Value}; a complete replay cannot be guaranteed.");
        }

        config.IsolationLevel = IsolationLevel.ReadCommitted;
        using var consumer = new ConsumerBuilder<byte[], byte[]>(config)
            .SetKeyDeserializer(Deserializers.ByteArray)
            .SetValueDeserializer(Deserializers.ByteArray)
            .Build();
        consumer.Assign(new TopicPartitionOffset(partition, watermarks.Low));
        await TaskStoreRestorer.RestoreAsync(
            store, watermarks.Low.Value, watermarks.High.Value,
            ReadAsync(consumer, partition, watermarks.High.Value, clock, timeout, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    internal static ConsumerConfig CreateReplayConsumerConfig(KafkaOptions options)
    {
        var config = options.CreateConsumerConfig();
        config.AllowAutoCreateTopics = false;
        config.EnablePartitionEof = true;
        config.AutoOffsetReset = AutoOffsetReset.Error;
        return config;
    }

    private static async IAsyncEnumerable<TaskChangelogReplayItem> ReadAsync(
        IConsumer<byte[], byte[]> consumer,
        TopicPartition partition,
        long endOffset,
        Stopwatch clock,
        TimeSpan timeout,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"Changelog {partition} did not reach offset {endOffset} before timeout.");
            }

            var result = consumer.Consume(remaining < PollInterval ? remaining : PollInterval);
            if (result is null)
            {
                continue;
            }

            if (result.IsPartitionEOF)
            {
                if (result.Offset.Value >= endOffset)
                {
                    yield return new TaskChangelogReplayItem(endOffset, false, null, null);
                    yield break;
                }

                continue;
            }

            if (result.Offset.Value >= endOffset)
            {
                yield return new TaskChangelogReplayItem(endOffset, false, null, null);
                yield break;
            }

            yield return new TaskChangelogReplayItem(
                result.Offset.Value + 1, true, result.Message.Key, result.Message.Value);
        }
    }
}
