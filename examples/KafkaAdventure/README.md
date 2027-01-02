# KafkaAdventure

Start a Kafka broker, then run `dotnet run --project examples/KafkaAdventure`. The configured broker
defaults to `127.0.0.1:19092`. Seed the monastery using the first request in `api.http`, or:

```sh
curl -X POST http://localhost:63939/locations -H 'Content-Type: application/json' \
  --data-binary @examples/KafkaAdventure/Locations.json
```

Open the application URL and use `look`, `go <direction>`, `take <item>`, `say <words>`, `inventory`,
`echo <message>`, or `help`. `look` lists the available items. Item names may contain spaces and
are matched case-insensitively. An item taken by one player is no longer available to others;
posting a location definition again resets that location's items to the supplied list.

The monastery contains clues to the Bell of Dawn. Discover the three words and speak them in the
final chamber; completion is recorded per player, so everyone can solve the mystery. The optional
`Locations.Lighthouse.json` provides a different, exploration-only world.

The browser keeps its player ID in local storage across reloads and visits. Clearing the
`kafka-adventure-player-id` entry starts a new player; tabs using the same browser storage share
the identity. Player position, inventory, and quest completion remain scoped to that ID.

Supported commands are forwarded directly from the keyed command stream into a single world stream,
preserving each player's command order. All world updates deliberately use one key and therefore one
partition: this keeps shared locations and inventories together but limits parallelism. Location
updates come from a separate topic and have no ordering guarantee relative to commands until they
reach the world stream.

Recovery is disabled by default. Local RocksDB state can be lost or stale after restart or reassignment.
To enable recoverable state, follow [the recovery setup](../../docs/kafka-adventure-recovery.md);
it requires named topologies, pre-provisioned changelogs, and a fresh group or a migration.
Kafka transactions do not make SignalR delivery exactly-once.

When upgrading an older example, stop the old consumers and drain `game-go`, `game-look`, and
`game-help` before switching: the new application no longer consumes those intermediate topics.
The changed command topology also gets a different unnamed state identity.
