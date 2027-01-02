namespace MinimalKafka.Stream;

// A position is the next offset after a record, or a verified position advancement
// without a record (for example, over compacted or aborted records).
internal sealed record TaskChangelogReplayItem(long Position, bool IsRecord, byte[]? Key, byte[]? Value);

internal static class TaskStoreRestorer
{
    // The source must provide all committed records in [startOffset, endOffset), in order,
    // and may advance positions without records only when it has verified those offsets.
    // A failure leaves partial local state: the caller must keep the task stopped and retry.
    internal static async Task RestoreAsync(
        ITaskKafkaStore store,
        long startOffset,
        long endOffset,
        IAsyncEnumerable<TaskChangelogReplayItem> items,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfNegative(startOffset);
        if (endOffset < startOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(endOffset));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await store.ClearAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var position = startOffset;
        if (position == endOffset)
        {
            return;
        }

        await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is null || item.Position <= position || item.Position > endOffset)
            {
                throw new InvalidOperationException("Changelog replay position is invalid or out of order.");
            }

            if (item.IsRecord)
            {
                if (item.Key is null)
                {
                    throw new InvalidOperationException("A changelog record must have a key.");
                }

                if (item.Value is null)
                {
                    await store.RestoreDeleteAsync(item.Key).ConfigureAwait(false);
                }
                else
                {
                    await store.RestoreUpsertAsync(item.Key, item.Value).ConfigureAwait(false);
                }
            }
            else if (item.Key is not null || item.Value is not null)
            {
                throw new InvalidOperationException("A changelog position advancement cannot contain a record.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            position = item.Position;
            if (position == endOffset)
            {
                return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Changelog replay ended before the required position.");
    }
}
