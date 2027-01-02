# Event-time windows

```csharp
app.MapStream<string, Order>("orders")
    .WithTopologyName("order-totals")
    .Window(TimeSpan.FromMinutes(1), grace: TimeSpan.FromSeconds(10))
    .Aggregate(seed: () => 0m, update: (total, order) => total + order.Amount)
    .Into((context, window, total) => Task.CompletedTask);

app.MapStream<string, Order>("orders")
    .Join<string, Payment>("payments")
    .OnKey()
    .Within(TimeSpan.FromMinutes(5), grace: TimeSpan.FromSeconds(10))
    .Into((context, key, pair) => Task.CompletedTask);
```

## Semantics

- Event time is the Kafka record timestamp. `Window` accepts a `timestamp` extractor, and `Within` accepts
  `leftTimestamp` and `rightTimestamp`. Times before the Unix epoch or beyond `DateTimeOffset.MaxValue` fail.
- Durations are whole milliseconds. Keys are required.
- Tombstones and null values are ignored: they neither retract state nor advance stream time.

### Tumbling aggregates

- Windows are `[start, start + size)`, aligned to the Unix epoch.
- Stream time is the largest event time seen by the partition. A record is dropped when
  `windowEnd <= streamTime - grace`, and closed window state is removed.
- The handler receives the updated aggregate for every accepted record. No final result is emitted on close.
- State is persisted with System.Text.Json. A topology name is required.

### Interval joins

- `Join` and `InnerJoin` followed by `Within` are both inner joins. Each matching pair satisfies
  `|leftTime - rightTime| <= interval`, and is emitted when its second record arrives.
- Lateness is per input: a record is dropped when it is more than `grace` behind that input's stream time.
- A buffered record expires when `time + interval < otherInputStreamTime - grace`, and is removed while
  processing the record that moves stream time past that point. Cleanup is driven by records, not by a timer.
- The raw headers of a buffered record are stored with it and passed to the serializer when it is matched.
- Both inputs need the same key type, the same serialized key bytes and matching partitioning.
  A topic cannot be joined with itself.
- `WithTopologyName` is optional without recovery, but only one unnamed interval join of the same two topics
  can be registered.

## State and recovery

State is kept per task in the store named `StreamWindowing.StateStoreName`. For recovery, name every topology,
add that store to `StateRecovery.StoreNames` and provision a compacted changelog per topology
(see [state recovery](state-recovery.md)).

The store is reserved for engine-managed state. Listing it for recovery and provisioning its changelog is fine,
but application code must not write to or delete from it: foreign entries can break window processing and expiry.
The reservation is not enforced.

## Limitations

- Without recovery, state is local, is not atomic with offset commits and may be stale after reassignment.
- Handlers can run again for a retried or redelivered record. Without recovery, an aggregate only detects
  redelivery of the last record applied to a window.
- A far-future timestamp advances stream time and causes later records to be dropped.
- Buffered join records are stored per key in one entry, which grows while the other input is idle or behind.
  Large hot keys can exceed changelog message limits.
- Purging enumerates the task's window store. Join cleanup does so on every record that expires something,
  which with steadily advancing stream time can be every record; the cost grows with the number of buffered keys.
- Late records are only logged at debug level.
- Hopping, sliding and session windows, suppression, left and outer interval joins are not supported.
