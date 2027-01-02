# Stream Branching in MinimalKafka
Stream branching allows you to split a Kafka stream into multiple branches based on custom logic. Each branch can process messages that match specific criteria, enabling targeted processing and routing.

## Example: Branching Movies by Genre

In the example below, movies are posted to a Kafka topic and then routed to different topics based on their genre:

```csharp

builder.MapPost("/movies", async (
    [FromServices] IKafkaProducer producer, 
    [FromBody] Movie movie) =>
{
    await producer.ProduceAsync("movies", movie.Id, movie);
});

builder.MapStream<Guid, Movie>("movies")
    .Branch(x => {
        x.Branch((k, v) => v.Genre == Genre.Drama).To("drama-movies");
        x.Branch((k, v) => v.Genre == Genre.Horror).To("horror-movies");
        x.Branch((k, v) => v.Genre == Genre.Fantasy).To("fantasy-movies");
        x.DefaultBranch("unknown-movies");
    });

```

## Diagram

```mermaid
flowchart TD
    A[POST /movies] --> B[Produce to movies topic]
    B --> C[MapStream movies]
    C --> D1{Genre == Drama?}
    D1 -- Yes --> E1[To drama-movies]
    D1 -- No --> D2{Genre == Horror?}
    D2 -- Yes --> E2[To horror-movies]
    D2 -- No --> D3{Genre == Fantasy?}
    D3 -- Yes --> E3[To fantasy-movies]
    D3 -- No --> E4[To unknown-movies]
```

## How It Works
- MapPost: Accepts movie data and produces it to the "movies" topic.
- MapStream: Consumes the "movies" topic as a stream of Movie records.
- Branch: Defines branching logic:
    - Predicates are checked in declaration order, and a message is sent to the first matching branch only.
    - DefaultBranch handles messages only when no branch predicate matches.

## Stream processing guarantees

Stream registrations process each message in a Kafka transaction. Messages produced through the current
`StreamContext` and the consumed offset are committed atomically. Consumers use `read_committed`, so they
do not see aborted transactional output. This requires a Kafka cluster configured to support transactions.
Stream registrations require the default `IKafkaProducer` implementation; replacing it with a custom
producer causes stream transaction initialization to fail clearly.

The stream store is not part of the Kafka transaction. Store updates and deletes can be replayed after a
failure, so treat handlers and any non-Kafka side effects as at-least-once and make them idempotent.
Producing through an `IKafkaProducer` resolved separately from `StreamContext.Producer` is also outside
the transaction.
Built-in retry and dead-letter middleware abort the failed attempt's Kafka outputs before retrying or
publishing to the dead-letter topic.

Stream processing requires keyed records. A null key fails processing. A record with a key and null value
(a Kafka tombstone) deletes that key from the stream store and skips the normal typed handler. Custom
stores implement `ITaskKafkaStore.RemoveAsync` to support tombstones.

## Benefits

- **Separation of Concerns**: Each branch processes only relevant messages.
- **Scalability**: Downstream consumers can subscribe to specific topics.
- **Maintainability**: Branch logic is centralized and easy to update.

## Use Cases

- Routing events by type or priority.
- Filtering messages for different microservices.
- Implementing content-based routing in event-driven architectures.
