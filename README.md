# MinimalKafka

![Github Release](https://img.shields.io/github/v/release/pmdevers/MinimalKafka) 
![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/pmdevers/MinimalKafka/.github%2Fworkflows%2Fbuild-publish.yml) 
![GitHub License](https://img.shields.io/github/license/pmdevers/MinimalKafka) 
![Github Issues Open](https://img.shields.io/github/issues/pmdevers/MinimalKafka) 
![Github Pull Request Open](https://img.shields.io/github/issues-pr/pmdevers/MinimalKafka) 
[![Scheduled Code Security Testing](https://github.com/pmdevers/MinimalKafka/actions/workflows/security-analysis.yml/badge.svg?event=schedule)](https://github.com/pmdevers/MinimalKafka/actions/workflows/security-analysis.yml)
![CodeRabbit Pull Request Reviews](https://img.shields.io/coderabbit/prs/github/pmdevers/MinimalKafka?utm_source=oss&utm_medium=github&utm_campaign=pmdevers%2FMinimalKafka&labelColor=171717&color=FF570A&link=https%3A%2F%2Fcoderabbit.ai&label=CodeRabbit+Reviews)


MinimalKafka is a Kafka consumer library designed to consume messages similarly to a Minimal API. This repository provides a streamlined and efficient way to work with Kafka consumers in .NET.

![Alt text](https://github.com/pmdevers/MinimalKafka/raw/main/assets/logo_256_background.png "Minimal Kafka logo")

## Why MinimalKafka

MinimalKafka helps .NET teams build Kafka-powered services with less boilerplate and more consistency.

- Familiar .NET patterns with DI-first setup and middleware-driven pipelines
- Built-in resilience with retry and dead-letter support
- End-to-end observability with CorrelationId propagation across consume/produce/retry/DLQ flows
- Flexible serialization support (JSON, Avro, Protobuf, Schema Registry)
- Stream processing helpers for joins, branching, and projections

If you want Kafka capabilities in .NET without heavy framework overhead, MinimalKafka provides a practical and production-ready path.

## Features

- Simple and minimalistic Kafka consumer setup
- Built to integrate seamlessly with .NET applications
- Utilizes the Confluent.Kafka for robust Kafka interactions

## Installation

To install MinimalKafka, use the NuGet package manager:

```bash
dotnet add package MinimalKafka
```
## Usage

### Setting Up a Kafka Consumer

Below is a basic example of how to set up a Kafka consumer using MinimalKafka. For more detailed examples, refer to the `example` folder in the repository.

```csharp
using MinimalKafka;

var builder = WebApplication.CreateBuilder(args);

.Services.AddMinimalKafka(config => 
{ 
    config.WithBootstrapServers("localhost:9092")
          .WithGroupId(Guid.NewGuid().ToString())
          .WithOffsetReset(AutoOffsetReset.Earliest); 
});

var app = builder.Build();

app.MapTopic("topic.name", (string key, string value) => {
    
    // Implement your code here
    return Task.CompletedTask;

}).WithGroupId("Topic 2");

await app.RunAsync();

```


### Aggregate projectors

Declare the key and state types on the projector so the generator can create its typed mapping:

```csharp
[AggregateProjector<string, User>]
public partial class UserProjector
{
    public static ApplyResults<User> Apply(string key, User? current, UserCreated @event) =>
        ApplyResults<User>.Ok(new User { UserId = @event.UserId, Name = @event.Name });
}
```

Register a transactional `IAggregateStore<string, User>`. Then map the projector; the projector itself does not need to be registered:

```csharp
builder.Services.AddSingleton<IAggregateStore<string, User>, UserStore>();

app.MapProjector<UserProjector>(config =>
{
    config.EventsTopic = "user-events";
    config.StateTopic = "users";
    config.ErrorTopic = "users-errors";
});
```

All three topic names are required.

To publish something other than the stored aggregate to the state topic, add `WithTransform`:

```csharp
app.MapProjector<UserProjector>(config =>
{
    config.EventsTopic = "user-events";
    config.StateTopic = "users";
    config.ErrorTopic = "users-errors";
})
.WithTransform((User user) => new UserSummary(user.UserId, user.Name))
.WithDeadLetter()
.WithRetry();
```

`WithDeadLetter` and `WithRetry` (from `MinimalKafka.Middleware.Resilience`) apply to consuming events, not to publishing the state output.

The store keeps the full `User`; only the published value changes. Call `WithTransform` directly after `MapProjector`, because other topic methods return a plain `TopicBuilder`. The lambda parameter type must be the projector's state type, and a state topic accepts one transform per key/state type. The transform runs while the event is processed, and its serialized result is saved with the outbox message. Every instance sharing the store therefore publishes the same value, even one without the transform. It can run more than once, so it should have no side effects and must not modify the state. If it throws or returns `null`, nothing is saved and processing fails like a failing projector, so `WithRetry` and `WithDeadLetter` apply. Instances that process events must all have the transform; during a rolling deployment that adds one, older instances still save the full state. Custom stores must persist `AggregateOutboxMessage.Payload`.

Mapping a projector automatically enables outbox dispatch for its key/state type pair. For a store without a mapped projector, `AddAggregateOutbox<TKey, TState>()` can explicitly enable dispatch. Projectors expose `ApplyAsync(context, key, current, cancellationToken)`. For each message, the processor loads an isolated snapshot, applies the event, and atomically saves the new revision, per-topic-partition checkpoints, and a pending output. The dispatcher publishes the output separately.

`IAggregateStore` is a contract. A production store must atomically compare the snapshot revision and persist the state, checkpoints, and pending message, return isolated copies, retain pending output across restarts, and coordinate its dispatch lease across all instances sharing that store. A lease is held during publication and acknowledgement, but a lost connection can release it while a publish is still in flight. The example in-memory implementation is **not durable**, only coordinates within one process, and copies keys and states with JSON serialization. Keys must have stable equality and hash codes while stored. Process each input topic partition in offset order; ordering between different partitions is not defined. Projector `Apply` methods can be retried on conflicts and must not perform non-idempotent external side effects.

Delivery is at least once with a durable store: a crash after publication but before acknowledgement may cause a duplicate. Outputs carry `x-aggregate-outbox-id` and `x-aggregate-revision` headers. Downstream consumers must deduplicate by ID and reject stale revisions per aggregate key when they require ordered state, including after ambiguous publication failures. A dispatcher publishes pending records in store commit order.

An exhausted aggregate concurrency conflict or aggregate storage failure bypasses the built-in dead-letter middleware and propagates, so the input offset is not committed by that middleware. Other custom middleware must likewise avoid swallowing those exceptions.

Aggregate readers use `LoadAsync`; implementations atomically save state and output with `CommitAsync`. Snapshots must include their actual input topic, partition, offset, and revision; do not infer checkpoints from legacy snapshots with missing metadata.

#### Storage serialization

The RocksDB, PostgreSQL and example in-memory stores persist data with their own `System.Text.Json` options. `WithJsonSerializer` only affects messages. Fields are included by default, so keys such as value tuples stay distinct. Configure converters or other settings needed for persisted keys and states separately:

```csharp
builder.Services.AddMinimalKafka(kafka =>
    kafka.WithAggregateStorageJson(json => json.Converters.Add(new JsonStringEnumConverter())));
```

Changing how existing data is written requires a data migration.

#### RocksDB storage

The `MinimalKafka.RocksDB` package provides local stream and aggregate/outbox storage:

```csharp
builder.Services.AddMinimalKafka(kafka =>
    kafka.WithRocksDB(options => options.DataPath = "kafka-data"));
```

`WithRocksDB` registers both stores, replacing the previously registered stream factory and open-generic aggregate store. The aggregate database is stored in `.minimal-kafka-aggregates` under `DataPath`; preserve the entire directory across restarts. RocksDB exclusively locks each database path, so only one process can own it at a time. Dispatchers in that process coordinate per key/state type, but this is not a shared database for horizontally scaled instances. Separate paths do not share aggregate state or an outbox.

Aggregate commits use a synchronized RocksDB write batch for the snapshot, checkpoints, and pending output. Keys and states use `System.Text.Json`; keys need a stable JSON representation. Aggregate stores are separated by key/state type, so changing type identities requires a data migration. Delivery is at least once, with the same downstream deduplication and revision requirements described above.

#### PostgreSQL storage

The `MinimalKafka.PostgreSQL` package uses EF Core and Npgsql for both stream storage and aggregate/outbox storage:

```csharp
builder.Services.AddMinimalKafka(kafka =>
    kafka.WithPostgreSQL(options =>
    {
        options.ConnectionString = builder.Configuration.GetConnectionString("KafkaStore")!;
        options.StoreNamespace = "my-service";
    }));
```

`WithPostgreSQL` automatically initializes its `minimal_kafka` schema at startup; the configured database user needs permission to create the schema, tables, and indexes. Schema version 1 is tracked in the database; an unsupported version causes startup to fail. The optional store namespace separates different applications sharing a database and must remain stable across restarts.

PostgreSQL uses `IOptions<PostgreSqlOptions>` and validates the connection string and namespace at startup. The provider captures these settings when initialized; changing them requires restarting the application. The previous string-based `WithPostgreSQL` overload has been removed.

The initializer does not migrate existing tables. Databases created by earlier development versions with the old aggregate schema need to be recreated before use.

Keys and states are persisted with `System.Text.Json`; keys must have a stable JSON representation. Aggregate stores are separated by namespace and key/state type: projectors using the same namespace and types share a store, and changing those type identities requires a data migration. Stream records are separated by namespace and physical topic. Indexed keys are subject to PostgreSQL's B-tree index-entry size limits. PostgreSQL uses advisory locks to serialize aggregate commits and coordinate dispatchers. Each instance keeps one dedicated, unpooled connection per aggregate store for dispatching; include these when sizing `max_connections`. Session advisory locks require a direct connection or a session-mode connection pooler.

PostgreSQL and Kafka do not share a transaction. If a database session is lost while a Kafka publish is in flight, its advisory lock may be released before that publish finishes. Downstream consumers requiring ordered state must reject stale `x-aggregate-revision` values and deduplicate `x-aggregate-outbox-id`, as described above.

##### Required server settings

The input offset advances once an aggregate commit is acknowledged, so the commit must survive a database crash:

| Setting | Required | How it is applied |
| --- | --- | --- |
| `fsync` | `on` | Server configuration (`postgresql.conf`); the provider cannot set it. |
| `full_page_writes` | `on` | Server configuration (`postgresql.conf`); the provider cannot set it. |
| `synchronous_commit` | `on` or `remote_apply` | Aggregate commits set `on` for their own transaction and keep `remote_apply`, whatever the server, role, database, or connection default is. |

`fsync` and `full_page_writes` are PostgreSQL's defaults; the provider does not check them. Stream store writes use the configured `synchronous_commit`, so leave it `on` if they must be durable too. Surviving failover to a standby also requires synchronous replication (`synchronous_standby_names`).

The `examples/PostgreSQLExample` project demonstrates publishing counter events, processing them with a PostgreSQL-backed aggregate and outbox, and querying the persisted state. Start Kafka and PostgreSQL, then set the PostgreSQL connection string through `ConnectionStrings__KafkaStore` (for example, using an environment variable). The database user needs schema-creation permissions. Kafka defaults to `127.0.0.1:19092`; override `Kafka__Common__bootstrap.servers` if necessary. If automatic topic creation is disabled, create `postgres-counter-events`, `postgres-counter-states`, and `postgres-counter-errors` first.

```sh
dotnet run --project examples/PostgreSQLExample -- --urls http://localhost:5000
curl -X POST http://localhost:5000/counters/example/increments
curl http://localhost:5000/counters/example
```

The POST returns once Kafka accepts the event; the GET may return 404 until the consumer processes it. Restart the application and query again to see the persisted state.

PostgreSQL integration tests use Testcontainers to start a disposable PostgreSQL container with durable write settings enabled. A running Docker-compatible container engine is required; the tests fail if it is unavailable. The options-only tests can run without a container:

```sh
dotnet test test/MinimalKafka.PostgreSQL.Tests/MinimalKafka.PostgreSQL.Tests.csproj -c Release
dotnet test test/MinimalKafka.PostgreSQL.Tests/MinimalKafka.PostgreSQL.Tests.csproj -c Release --filter FullyQualifiedName~PostgreSQLOptionsTests
```

An `Apply` handler may take the key as its first parameter, as in `Apply(string key, User? current, UserCreated @event)`. Two-parameter handlers remain supported. The state-only `IAggregateProjector<TState>` and `[AggregateProjector<TState>]` APIs have been removed; specify both key and state types when migrating.

Projectors can use constructor-injected services in instance `Apply` methods. Register their dependencies with appropriate lifetimes. A new projector is created and disposed per message using the message's service scope, even if the projector type is registered in dependency injection.

```csharp
builder.Services.AddScoped<IUserPolicy, UserPolicy>();

[AggregateProjector<string, User>]
public partial class UserProjector(IUserPolicy policy)
{
    public ApplyResults<User> Apply(User? current, UserCreated @event) =>
        policy.CreateUser(current, @event);
}
```

### Kafka Stream Processing

Task-store changelog recovery is [opt-in](docs/state-recovery.md). It requires stable named topologies,
declared stores, and pre-provisioned compacted topics; disabled mode preserves the existing fluent behavior.
No general stateful exactly-once guarantee is claimed.

Often we want to join 2 topics and produce the outcome of this into a new topic

```mermaid
flowchart LR
    A[Topic A] -->|Consume| C
    B[Topic B] -->|Consume| C
    C{{Processor}} -->|Produce| D[Topic C]
```

#### Join Streams

This can be achieved with the following code

```csharp

// Join 2 streams
app.MapStream<Guid, DatamodelA>("topic-a")
   .Join<Guid, DatamodelB>("topic-b").OnKey()
   .Into(async (c, k, v) =>
    {
        await c.ProduceAsync<Guid, DatamodelC>("topic-c", k, new(k, v.Item1.DataA, v.Item2.DataB));
    });
```

#### Store Projection

Each service who is interested in this can consume this model and store this for later use.

```mermaid
flowchart LR
    A[Topic C] -->|Consume| C
    C{{Processor}} --> D[(Database)]
```

```csharp
// Project to local storage
app.MapStream<Guid, DatamodelC>("topic-c")
    .Into(async (c, _, v) =>
    {
        var store = c.RequestServices.GetRequiredService<IStore>();
        await store.SaveAsync(v);
    });

```

#### Stream Proccessing

Or some other complicated stuff and produce to other topic

```mermaid
flowchart LR

subgraph Process Logic
    Logic{DoStuff} <--> Database[(Database)]
    Logic <--> HttpClient    
end

subgraph Stream Process
    Consumer[Topic-C] -->|Consume| Processor
    Processor{{Processor}} --> Producer
    Producer[Topic]
end

Processor <--> Logic
```

```csharp
app.MapStream<Guid, DatamodelC>("topic-c")
    .Into(async (c, _, v) =>
    {
        // Some Extreme Complicated task.
        var result = DoStuff();

        await c.ProduceAsync("other-topic", result.Id, result);
    });
```

## Stream Branching

You could also branch a topic in different topics for different processes

```mermaid
flowchart LR
    A[Topic-A] -->|Consume| B{{Processor}}
    B -->|branch| C[/branch v1/]
    B -->|branch| D[/branch v2/]
    B -->|branch| E[/branch v3/]
    B -->|branch| F[/branch ??/]
    C -->|Produce| G[Topic-1]
    D -->|Produce| H[Topic-2]
    E -->|Produce| I[Topic-3]
    F -->|Produce| J[Unknown]
```

```csharp

app.MapStream<Guid, DatamodelA>("topic-a")
   .Branch(x =>
   {
       x.Branch((_, v) => v.DataA == "v1", (c, k, v) => c.ProduceAsync("topic-1", k, v));
       x.Branch((_, v) => v.DataA == "v2", (c, k, v) => c.ProduceAsync("topic-2", k, v));
       x.Branch((_, v) => v.DataA == "v3", (c, k, v) => c.ProduceAsync("topic-3", k, v));
       x.DefaultBranch((c, k, v) => c.ProduceAsync("unknown", k, v));
   });
```

## Streaming Command Proccessor


```mermaid
flowchart LR
A[Topic-A] -->|Consume| C{{Processor}}
B[Topic-B] -->|Produce| C
C -->|branch| D[/Create/] 
C -->|branch| E[/Addition/]
C -->|branch| F[/Subtract/]
D -->|Produce| G[Topic-B]
E -->|Produce| G[Topic-B]
F -->|Produce| G[Topic-B]
```

```csharp
app.MapStream<Guid, DatamodelA>("topic-a")
   .Join<Guid, DatamodelB>("topic-b").OnKey()
   .Branch(x =>
   {
       // Initial Create Command
       x.Branch((_, v) => v.Item1?.DataA == "Create", async (c, k, v) => {
           if(v.Item2 != null) 
            {
               return;
           }
           await c.ProduceAsync("topic-b", k, new DatamodelB(k, 1));
       });

       // Add Command
       x.Branch((_, v) => v.Item1?.DataA == "Addition", async (c, k, v) =>
       {
           if(v.Item2 == null) 
           { 
               return;
           }

           await c.ProduceAsync("topic-b", k, v.Item2 with { DataB = v.Item2.DataB + 1 });
       });
       
       // Subtract Command
       x.Branch((_, v) => v.Item1?.DataA == "Subtract", async (c, k, v) =>
       {
           if (v.Item2 == null)
           {
               return;
           }

           await c.ProduceAsync("topic-b", k, v.Item2 with { DataB = v.Item2.DataB - 1 });
       });
   });
```


In this way you can chain topics together without interfering chancing 




## Contribution

Contributions are welcome! Please submit a pull request or open an issue to discuss your ideas or improvements.

## License

This project is licensed under the MIT License.

## Contact

For any questions or support, please open an issue in the repository.