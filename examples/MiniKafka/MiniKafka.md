# MiniKafka

A minimal, in-memory C# take on [x-sushant-x/miniKafka](https://github.com/x-sushant-x/miniKafka), a Kafka-inspired log broker written in Go. It is a learning project and is **not** production ready. It is independent of the MinimalKafka library.

## How it works

```text
Client --TCP--> BrokerServer --> Broker --> Topic --> Partition (append-only log)
```

- **Partition** (`Broker.cs`): an append-only list of records. A record's offset is its index in the list. Reads return up to `max` records starting at an offset.
- **Topic**: a named set of partitions. A keyed record always goes to the same partition (FNV-1a hash of the key modulo the partition count). Keyless records are spread round-robin.
- **Broker**: holds the topics and exposes `CreateTopic`, `Produce` and `Fetch`.
- **Protocol** (`Network.cs`): every message is a frame `[int32 length][payload]`.
  - Request payload: `[byte op][arguments]`, with ops `1` CreateTopic, `2` Produce and `3` Fetch.
  - Response payload: `[byte status][body]`. Status `0` is success; status `1` is followed by an error string.
- **BrokerServer / BrokerClient**: one task per connection on the server; the client serializes requests over a single connection.

## Usage

```bash
dotnet run --project examples/MiniKafka -- serve 5555

# in another terminal
dotnet run --project examples/MiniKafka -- create orders 3 5555
dotnet run --project examples/MiniKafka -- produce orders hello userA 5555
dotnet run --project examples/MiniKafka -- fetch orders 0 0 5555
```

The port argument is optional and defaults to `5555`. The broker listens on `127.0.0.1` only.

## Status

The code builds, but the TCP protocol has not been exercised end to end and there are no automated tests.

## Still to implement

- Tests for the broker, protocol and CLI.
- Persistence: write-ahead log, store and index files, segment rotation, CRC32 checksums and recovery on restart. Everything is lost when the broker stops.
- Consumer groups and committed offsets.
- Retention and compaction.
- A configurable listen address and broker configuration file.
- Raft consensus, leader election and partition replication across several brokers.
- Metadata for clients (which broker owns which partition).
- Limits and backpressure (maximum frame size is fixed, no per-topic limits).
