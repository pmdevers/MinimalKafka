namespace MinimalKafka.Stream;

/// <summary>Shared definitions for event-time windowed stream operators.</summary>
public static class StreamWindowing
{
    /// <summary>
    /// The task store holding window state and stream time. With state recovery enabled, declare this name in
    /// <see cref="StreamStateRecoveryOptions.StoreNames"/>. The topic naming convention is not applied to it.
    /// </summary>
    /// <remarks>
    /// This store is reserved for engine-managed state. Applications must not write to or delete from it;
    /// foreign entries can break window processing and expiry. The reservation is not enforced.
    /// </remarks>
    public const string StateStoreName = "minimalkafka-window-state";
}

/// <summary>An epoch-aligned event-time window for one key.</summary>
/// <param name="Key">The message key.</param>
/// <param name="Start">The inclusive window start (UTC).</param>
/// <param name="End">The exclusive window end (UTC).</param>
public sealed record StreamWindow<TKey>(TKey Key, DateTimeOffset Start, DateTimeOffset End);