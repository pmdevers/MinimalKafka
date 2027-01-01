# Stream engine design

The public stream-building surface remains the current `MapStream` API. Its builders produce an internal
`StreamTopologyDefinition`; the runtime can change without requiring callers to rewrite their stream
registrations. Replacing `IKafkaStore` is allowed as the state model evolves.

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

`StreamTopologyCompiler` currently registers each node's input handlers with `TopicRegistry` as a transitional
backend. This preserves current execution behavior while the topology model is established. The partition-task
runtime should consume the topology definitions directly and replace this adapter; task scheduling and state
restoration are not implemented by this model alone.

## Semantics to preserve

- `Branch` selects only the first matching branch, then the default only if none matched.
- Stream input tombstones remove the keyed state and skip typed processing; null keys are rejected.
- Existing fluent API call sites remain unchanged. Intentional behavior changes must be documented and tested.

Task ownership, changelog-backed state restoration, event-time windows, and atomic state/output/offset commits are
separate engine responsibilities tracked by the linked implementation issues.
