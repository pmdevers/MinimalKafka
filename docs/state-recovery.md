# Opt-in stream state recovery

Recovery is disabled by default. Existing `MapStream`, joins, branching and local store behavior are
unchanged when it is disabled. Enabling recovery adds a transactional changelog and a
restore-before-handler gate to the existing partition-task runtime.

```csharp
var recovery = new StreamStateRecoveryOptions
{
    Enabled = true,
    ApplicationId = "orders-app", // must equal the consumer group ID
    StoreNames = ["orders", "customer-state"],
    RestoreTimeout = TimeSpan.FromSeconds(30)
};

services.AddMinimalKafka(builder => builder
    .WithGroupId("orders-app")
    .WithConfiguration(options => options.StateRecovery = recovery));

app.MapStream<string, Order>("orders")
    .WithTopologyName("orders-state-v1")
    .Into(async (context, key, order) =>
    {
        var store = context.GetTopicStore("customer-state");
        // Existing typed store extension methods can also be used.
        await store.AddOrUpdateAsync(key, order);
    });
```

## Provisioning and identity

Before starting consumers, provision one topic for **each declared store and named topology**:

```csharp
string topic = recovery.GetChangelogTopicForNamedTopology("orders-state-v1", "customer-state");
```

Names are physical Kafka topic names, derived from a SHA-256 hash of the application, compiled topology
identity and store name. The topic naming convention is not applied to changelogs. Declare **physical**
store names after the configured naming convention, including each source store automatically used by
the stream operators, join stores, and every possible dynamic `GetTopicStore` name. Every declaration
is restored for every topology task; undeclared access fails rather than silently using local-only state.
All recovery-enabled streams must use `WithTopologyName`.

Configure `cleanup.policy=compact` **without `delete`**; the runtime checks this. Provision enough
partitions to address each source task partition, appropriate replication/minimum in-sync replicas,
and sufficient tombstone retention for the deployment. The runtime neither creates topics nor
changes their configuration. Keep application/group ID, topology name, store names, key/value
serialization and source layout stable. Changing them is a migration, not automatic recovery.
Do not share an application identity between independently consuming groups.

## Processing, transactions and failures

- A task becomes eligible only when all co-partitioned sources are locally owned. Its declared stores
  are cleared and replayed before its first handler. Each restart/reassignment restores again, including
  persistent backends; local files are not treated as a trusted checkpoint.
- Replay reads committed records through a captured uncommitted high watermark. Missing partitions,
  nonzero log starts, invalid records and unfinished transactions fail or time out; partial restored
  state is never handed to a handler. Replay can block polling, so configure restore deadlines and
  `max.poll.interval.ms` appropriately for the number/size of stores.
- Store handles buffer copied serialized values and tombstones per message attempt. Reads and enumeration
  see staged changes. Retry and DLQ handling discard **all** attempted task changes before restarting
  the Kafka transaction. Framework state failures bypass retry/DLQ rather than advancing poisoned state.
- The same transactional Kafka producer writes each store's explicit task partition, per-source
  next-offset checkpoints, normal Kafka output and consumed offsets. Local backends are updated only
  after Kafka commit. Transaction/changelog/local-apply failures stop processing. After a successful
  Kafka commit but failed local apply, restarting restores the committed changelog.
- Checkpoints must agree exactly with every source partition's **actual committed group offset**.
  A checkpoint with an unset group offset is rejected; missing checkpoints are allowed only for
  unset/zero commits. An empty recreated changelog is rejected even with input rewound to zero while
  positive commits exist. Input records preceding their group commit are rejected as unsafe rewinds.
  Physical record offsets need not equal checkpoint offsets: aborted/compacted input gaps are supported.
  Introducing stores after processing started, changing group offsets, or enabling recovery for an
  existing advanced group can fail closed and require an explicit migration/new group.
- The default runtime caches one transactional producer per active input topic-partition and
  disposes it when that partition is released or the consumer shuts down. Its transactional ID is a
  stable hash of the consumer group, input topic, and partition. A successor initializing that same
  ID fences the prior producer epoch for that input partition; unrelated groups and partitions use
  different IDs. `SendOffsetsToTransaction` still validates consumer-group ownership at commit.
  Fencing is per consumed source topic-partition, not one producer epoch for an entire multi-source
  topology task: each source topic partition has its own producer, and each input record transaction
  commits only that record's input offset along with its output and state changes. Fatal
  initialization, commit, and fencing failures are not recovered automatically; message-processing
  exceptions can still be handled by configured retry or dead-letter middleware. These guarantees
  do not establish general stateful exactly-once processing; external side effects are not rolled back.
- During a rolling upgrade from versions that used random transactional IDs, the new stable IDs
  cannot fence those old producer instances. Consumer-group metadata still validates ownership when
  they try to commit input offsets, but an old in-flight changelog transaction may remain open and
  hold back read-committed restoration until it commits, aborts, or times out. Stop old-version
  consumers and allow their transactions to resolve before relying on successor recovery; restoration
  remains bounded by `RestoreTimeout`.

## Backend and lifecycle boundary

Configure the selected backend/custom factory inside the `AddMinimalKafka` callback, so the runtime can
decorate it. Recovery requires a container-owned singleton type/factory registration; scoped/transient
registrations are rejected when enabled, and externally owned instance descriptors are left untouched
and cannot enable recovery. Disabled mode preserves their original lifetimes and disposal ownership.
Replacing `IKafkaStoreFactory` afterwards is rejected when recovery is enabled. Backends
participate through the existing task-scoped clear/restore methods; in-memory and RocksDB need no separate
changelog implementation. Give persistent backends a separate namespace/path per application; the
application ID scopes Kafka topics, not the backend's configured local path. The runtime also retains a serialized in-memory snapshot for staged reads
and enumeration, so this mode is not suitable for state larger than available memory.

Access stores through `StreamContext` or the injected decorated factory **inside an awaited owning stream
handler**. Out-of-task, wrong-partition, undeclared, escaped/stale handles, and handler calls to
clear/restore methods are rejected. Do not resolve concrete backend types or retain an undecorated factory:
those bypass the supported recovery boundary. Detached/background handler work and custom middleware
that swallows errors or manually restarts transactions are unsupported.

No local-store durability, broker-loss durability, unlimited retention, standby replication, automatic
repartitioning/migration, or stateful exactly-once guarantee is claimed.

**Undetectable loss boundary:** there is no independent durable application manifest or topic-ID history.
If the changelog and all evidence of source progress are lost/reset together (for example, expired/deleted
group offsets plus recreated input/changelog topics beginning at zero), an empty task is indistinguishable
from a brand-new application. Recovery cannot detect that loss. It also trusts Kafka's committed-record
integrity and compaction semantics; it cannot prove that a checkpoint's associated data was not lost through
broker corruption or external rewriting. Protect topics and group offsets operationally; do not treat this
mode as a backup or disaster-recovery guarantee.

## Tests

Focused brokerless tests cover staging, transaction failure, ownership, replay envelopes, retry/DLQ
rollback and incomplete checkpoints. Opt-in `StreamStateRecoveryKafkaTests` exercises fresh-host recovery,
dynamic stores, tombstones, retries, DLQ, and missing/recreated changelogs against a uniquely named broker:

```sh
MINIMALKAFKA_KAFKA_INTEGRATION=1 DOCKER_HOST="unix://$XDG_RUNTIME_DIR/podman/podman.sock" \
  dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release \
  --filter FullyQualifiedName~StreamStateRecoveryKafkaTests
```

Run broker-backed suites serially on shared machines. Tests remove only their own named containers.

`StreamStateReassignmentKafkaIntegrationTests` runs the same ownership-transfer scenario with in-memory
and RocksDB backends. Two hosts join the same group before the original owner leaves; the new owner's
first handler must observe the latest update, an absent tombstoned key, and an unchanged key. Committed
input offsets and handler observations also verify that old input is not replayed. RocksDB hosts use
separate local directories, so the new host cannot recover from the original owner's files.

```sh
MINIMALKAFKA_KAFKA_INTEGRATION=1 DOCKER_HOST="unix://$XDG_RUNTIME_DIR/podman/podman.sock" \
  dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release \
  --filter FullyQualifiedName~StreamStateReassignmentKafkaIntegrationTests
```

`StreamStatePostgreSqlReassignmentKafkaIntegrationTests` repeats graceful ownership transfer with
isolated Kafka and PostgreSQL containers. Both hosts share the test database but use different
`StoreNamespace` values. The successor's namespace starts empty; its first handler sees the restored
update, tombstone and unchanged key, then performs another update/delete. Subsequent input and direct
database assertions verify persistence in the successor's namespace without changing the original
owner's state. Prior input is not replayed.

```sh
MINIMALKAFKA_KAFKA_INTEGRATION=1 DOCKER_HOST="unix://$XDG_RUNTIME_DIR/podman/podman.sock" \
  dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release \
  --filter FullyQualifiedName~StreamStatePostgreSqlReassignmentKafkaIntegrationTests
```

`StreamStateTransactionFaultKafkaIntegrationTests` stalls an owner's active handler transaction
until `max.poll.interval.ms` expires. The successor's assignment fences the old producer; the test
checks committed output visibility, recovered state and input offsets. This simulates stalled-member
eviction, not an operating-system process kill.

These tests do not cover abrupt process loss, broker failure, multi-partition backend recovery, or
long-retention compaction/tombstone expiry.
