# KafkaAdventure opt-in recovery

KafkaAdventure keeps recovery **disabled** by default and retains the existing consumer group
(`AppDomain.CurrentDomain.FriendlyName + "-test"`). Streams remain unnamed when disabled; changing
a stream's shape can change its unnamed identity. RocksDB alone is not a recovery checkpoint.

Opt in through `KafkaAdventure:Recovery` in configuration, or environment variables:

```sh
KafkaAdventure__Recovery__Enabled=true \
KafkaAdventure__Recovery__ApplicationId=KafkaAdventure-recovery-v1 \
dotnet run --project examples/KafkaAdventure
```

Do not start consumers until the changelogs below are provisioned. `ApplicationId` also sets the
consumer group ID; the default enabled identity is `KafkaAdventure-recovery-v1`. Keep it stable
across hosts and restarts. `RestoreTimeout` defaults to `00:00:30`.

## Topologies and stores

Feature mappings use the public helper
`AdventureRecovery.NameIfEnabled<TKey,TValue>(IApplicationBuilder app, StreamSourceBuilder<TKey,TValue> source, string name)`.
It returns the same builder, calls `WithTopologyName(name)` only when recovery is enabled,
and leaves disabled mappings unnamed. Names must remain unique and stable:

| Topology name | Source store |
| --- | --- |
| `adventure-commands` | `game-commands` |
| `adventure-locations` | `game-locations` |
| `adventure-world` | `game-world` |
| `adventure-output` | `game-response` |

The complete logical store declaration is `game-commands`, `game-locations`, `game-world`,
`game-response`, `locations`, `player-positions`, `player-inventories`, and `player-quests`. Configuration resolves
**all eight** through the same topic naming convention as stream mappings and `GetTopicStore`,
including dynamic stores. The example's default suffix comes from the lowercased
`ASPNETCORE_ENVIRONMENT` (including a trailing `-` when that variable is unset).
Do not substitute logical names when provisioning.

## Provisioning

Resolve the configured options from the built application to obtain exact physical names:

```csharp
var recovery = app.Services.GetRequiredService<IOptions<KafkaOptions>>().Value.StateRecovery;
string[] topologies = [
    "adventure-commands", "adventure-locations", "adventure-world", "adventure-output"
];
foreach (var topology in topologies)
{
    foreach (var physicalStore in recovery.StoreNames.Order(StringComparer.Ordinal))
    {
        Console.WriteLine(recovery.GetChangelogTopicForNamedTopology(topology, physicalStore));
    }
}
```

The snippet uses `Microsoft.Extensions.Options`, `MinimalKafka` and normal DI imports.
Run it in a provisioning utility or before starting the host, with the same configuration.
Provision **32 changelogs**: each of four named topologies × every one of eight declared physical
stores, even if a handler does not currently access a particular store. Each declaration is restored
for every task. Hash-derived changelog names are already physical; never apply a prefix/suffix again.

For each emitted topic use, for example:

```sh
kafka-topics.sh --bootstrap-server localhost:19092 --create \
  --topic "$CHANGELOG" --partitions "$PARTITIONS" --replication-factor "$REPLICAS" \
  --config cleanup.policy=compact
```

`cleanup.policy` must be **compact only**, not `compact,delete`. Choose at least as many partitions
as the corresponding topology's input topic, plus suitable replication, minimum in-sync replicas
and tombstone retention. Provision input/output topics separately. The runtime validates changelogs
but does not create or reconfigure them.

## First enablement and migration

Use a **fresh group/application ID** and new changelogs when first enabling recovery on an
installation whose old group has processed input. Existing positive committed offsets without
matching changelog checkpoints fail closed; local RocksDB state cannot bootstrap them.
Retain the input history needed to rebuild state and account for replayed application outputs.
Stop old consumers and let in-flight transactions resolve before starting the new deployment.
Set `KafkaAdventure__RocksDbPath` to a separate local directory for each application instance;
otherwise RocksDB uses the library's default path.

Treat changes to group/application ID, topology names, physical store naming, serializers or source
partition layout as explicit migrations. Do not reset offsets or delete/recreate changelogs for a
running group. Adding stores after processing started can also require a fresh group. Turning recovery
off selects unnamed identities; it does not migrate recovered state back.

## Limits

Recovery gates handlers on committed changelog replay and transactionally records Kafka state,
outputs and consumed offsets; it does not roll back SignalR or other external side effects.
It is not a general stateful exactly-once or disaster-recovery guarantee. It has no automatic
repartitioning, migration, standby replication or backup. Restore time and polling limits must cover
all eight stores per task; staged state also requires enough memory. Access stores only inside awaited
owning stream handlers. Protect group offsets, changelog retention and broker data: simultaneous loss
of changelogs and all source progress can be indistinguishable from a fresh application.

See [the complete recovery contract and operational limits](state-recovery.md).
