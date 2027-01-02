# Stream engine design

The public stream-building surface remains the current `MapStream` API. Its builders produce an internal
`StreamTopologyDefinition`; the runtime can change without requiring callers to rewrite their stream
registrations. State-store implementations use the task-scoped `ITaskKafkaStore` contract.

## Current topology model

Each fluent registration compiles to a small graph:

- `StreamSourceNode` identifies a resolved input topic and its key/value CLR types.
- `StreamOperatorNode` identifies the operation, source-node inputs, one handler binding per input, and any
  explicitly configured output topic names.
- `StreamTopologyDefinition` groups those nodes.

The currently supported terminal operations are process (`Into`), branch, table materialization, key join, and
predicate join. Source and operator IDs are local to a topology. Topology IDs are deterministic fingerprints of
the source topics, operator kind, and declared outputs, so adding an unrelated registration does not change task
identity. Definitions with the same fingerprint belong to the same task group. Validation rejects
missing/duplicate source references and handler bindings that do not match the operator inputs.

`StreamTopologyCompiler` registers source topics with `TopicRegistry` for subscription and configuration;
stream handlers remain in the topology and are dispatched through `StreamTaskManager`. Ordinary topic handlers
retain their existing path. A task is identified by topology ID and partition. A multi-source task becomes
ready only when every source's corresponding partition is assigned locally; otherwise the consumer pauses and
rewinds that input. An incompatible or incomplete assignment can therefore leave a join paused indefinitely.

## Semantics to preserve

- `Branch` selects only the first matching branch, then the default only if none matched.
- Stream input tombstones remove the keyed state and skip typed processing; null keys are rejected.
- Existing fluent API call sites remain unchanged. Intentional behavior changes must be documented and tested.

## Current support and gaps

| Capability | MinimalKafka status | Kafka Streams / Streamiz comparison |
| --- | --- | --- |
| Typed processing and branching | Supported by the current fluent API; branching is first-match. | Both provide topology DSLs; APIs and operators differ. |
| Partition tasks | Implemented for assigned source partitions; broker-backed reassignment is not yet verified. | Partition-based task execution is a core capability. |
| Local state | In-memory, RocksDB, and PostgreSQL stores are isolated by task and store name. | Both provide managed state stores with recovery facilities. |
| Key and predicate joins | Local task-partition state only; join sources must be assigned together. Predicate matches in other partitions are not found. | Richer join and repartitioning capabilities; semantics depend on the operator. |
| Shared tables | Not supported across independent topology IDs; `GetTopicStore` accesses the current task's store. | Table and global-table capabilities are more extensive. |
| State recovery | Restore-only store operations and an internal bounded replay applier exist, but are not wired into the runtime. No changelog is produced or restored before processing. | Changelog-backed state recovery is supported. |
| Transactions | Kafka output and input offsets are transactional; local state mutations are not atomic with them. | Stateful exactly-once support is available subject to each engine's configuration and guarantees. |
| Event-time windows | Not implemented. | Windowed operations are available; supported variants differ. |
| Topology testing | An internal brokerless test driver exercises compiled task handlers and state; an opt-in broker test covers graceful reassignment and committed offsets. Recovery tests are pending. | Dedicated topology testing facilities are available. |

Task ownership, changelog-backed state restoration, event-time windows, and atomic state/output/offset commits are
tracked by the linked implementation issues. Identical source/operator/output fingerprints currently share a
task identity, so independent registrations with the same shape can share stores; the fingerprint does not
include delegate identity or key/value types.

Use `app.MapStream<TKey, TValue>("topic").WithTopologyName("unique-name")` to assign a stable,
application-unique identity to a topology, including joins. Named registrations with the same name are
rejected. Keep the name and the meaning of its state consistent across deployments: changing the name
selects a different task-store namespace and does not migrate existing data. Unnamed registrations retain
their existing fingerprint and sharing behavior. Naming a topology alone does not enable recovery.

There is currently **no runtime changelog topic naming or configuration**: stream tasks do not create, write,
or consume changelogs.
An internal Kafka transport can write raw records using a caller-supplied producer and replay a single
partition into a store, but it is not connected to stream processing. It reads committed records against a
captured uncommitted high watermark and times out if an open transaction prevents reaching that boundary.
It rejects a nonzero log start before clearing state, and uses `auto.offset.reset=error` so an out-of-range
read during replay fails rather than resetting. A failure after clearing can leave partial state. The caller
must provision the topic with suitable compaction and retention, isolate application/topology/store identities,
fence writers and task ownership before taking the snapshot, and keep the store inaccessible after failed or
cancelled replay. The transport does not validate topic configuration, prevent writes after its snapshot,
or detect topic recreation or deletion that resets the log to offset zero. Watermark queries and store
operations are not immediately cancellable.
The internal replay applier clears a stopped store, applies serialized values and tombstones through the
restore-only methods, and fails unless its input reports reaching the requested end position. It cannot itself
verify the source's positions, and is not a Kafka reader or a task readiness gate. On replay failure or
cancellation, local state may be partially restored and must not be used; retry must clear it again. A future
reader must verify ordered coverage through the end position, including gaps due to compaction or aborted
transactions, rather than treating an early EOF as success.

Automatic recovery requires a durable, collision-safe identity for each independent registration, discovery of
every store a task can access (including dynamic `GetTopicStore` calls), transactional changelog records and
input offsets, and a rebalance-safe restore-before-processing gate. Until then, a restart or reassignment can
lose in-memory state or reuse stale persistent state; a failed/aborted transaction can also leave local writes
behind. Do not rely on these stores for durable or exactly-once state.

The former `IKafkaStore` and unscoped `IKafkaStoreFactory.GetStore(string)` APIs have been removed.
`StreamContext.GetTopicStore` returns `ITaskKafkaStore` and requires an active stream task; custom store
factories must implement the task-scoped contract, including clear and restore operations. Existing legacy
unscoped store data is not automatically migrated.

## Testing

Run the brokerless driver tests with
`dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj --filter FullyQualifiedName~TopologyTestDriverTests`.
The driver invokes the task manager directly with an in-memory store and recording producer. It does not model
Kafka consumer polling, middleware, offset commits, transactions, changelog restoration, or broker rebalances.
