# ADR 0001: PostgreSQL as the only relational EF Core provider for now

- **Status:** Accepted
- **Date:** 2026-12-30

## Context

`MinimalKafka.PostgreSQL` uses EF Core and Npgsql to provide stream storage and
aggregate/outbox storage. `MinimalKafka.RocksDB` is a separate, non-EF Core
local storage implementation. The aggregate store must atomically compare revisions
and persist state, checkpoints, and output; return pending output in commit
order; and coordinate dispatch across application instances. See
[`IAggregateStore`](../src/MinimalKafka/Stream/Aggregate/IAggregateStore.cs).

The implementation relies on PostgreSQL-specific schema initialization,
upserts, identity columns, and advisory locks. Replacing `UseNpgsql` alone
would not make the implementation portable or preserve its guarantees.

## Decision

Keep PostgreSQL as the only supported relational EF Core provider for now. Do
not introduce a generic EF Core storage layer until another relational provider
is needed. This decision does not exclude RocksDB or other non-EF Core stores.

When a second relational EF Core provider is needed, extract the reusable relational EF Core
implementation and add explicit provider-specific adapters, with PostgreSQL as
the first adapter. Support only providers whose required behavior has been
implemented and verified; accepting an EF Core options callback alone does not
make arbitrary providers supported.

## Consequences

- The current EF Core implementation stays simple and can use PostgreSQL
  features directly, but applications needing another relational EF Core
  database must wait for a provider.
- A future extraction will require design and testing work. It should preserve
  existing PostgreSQL behavior and assess compatibility with existing data and
  callers before changing the schema or public API.
- Delivery remains at least once: PostgreSQL and Kafka do not share a
  transaction. A lost lease can overlap an in-flight publish, so consumers that
  require ordered state must deduplicate message IDs and reject stale aggregate
  revisions.

## Future implementation suggestion

1. Introduce a shared relational EF Core project for common models,
   serialization, reads, and transaction orchestration. Keep PostgreSQL as a
   provider package or adapter and move only genuinely shared behavior into the
   common layer.
2. Define provider-specific operations for schema initialization and
   versioning, stream upserts, first-insert conflict classification, commit
   serialization and sequencing, and cross-instance dispatch leases. Include
   provider-specific mappings for identity generation, binary keys, indexes,
   and collation where necessary.
3. Keep revision comparison and snapshot, checkpoint, and outbox writes atomic.
   Handle concurrent first inserts as well as updates. A concurrency token alone
   does not guarantee commit order across aggregate keys: sequence values can be
   allocated before transactions commit. Serialize commits per store or use
   another provider-specific mechanism that preserves that order.
4. Hold the dispatch lease through publication and acknowledgement. Define how
   connection or lease loss is detected and retain the documented at-least-once
   and stale-revision semantics; do not silently substitute process-local locks.
5. Design initialization for existing shared databases and schema versioning.
   `EnsureCreatedAsync` is not a drop-in replacement: it does not initialize
   tables when the database already contains tables and does not integrate with
   migrations. Choose provider-specific migrations or initialization as
   appropriate.
6. Test each supported provider against a real database: concurrent first
   inserts and revision conflicts, transaction rollback, cross-key commit
   ordering, lease exclusion and loss, schema startup with existing tables,
   and restart recovery. EF Core's in-memory provider cannot establish these
   relational and cross-process guarantees.

## References

- [PostgreSQL storage](../README.md#postgresql-storage)
- [EF Core concurrency handling](https://learn.microsoft.com/en-us/ef/core/saving/concurrency)
- [EF Core schema creation](https://learn.microsoft.com/en-us/ef/core/managing-schemas/ensure-created)
