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

Register an `IAggregateStore<string, User>` in dependency injection, then map the projector. The projector does not need to be registered:

```csharp
builder.Services.AddSingleton<IAggregateStore<string, User>, UserStore>();

app.MapProjector<UserProjector>(config =>
{
    config.EventsTopic = "user-events";
    config.StateTopic = "users";
    config.ErrorTopic = "users-errors";
});
```

All three topic names are required. Projectors expose `ApplyAsync(context, key, current, cancellationToken)` and a generated `ProcessAsync(context, key, options, cancellationToken)` method that delegates to `AggregateProcessor<TKey, TState>` using the context's services. The mapping creates the projector and calls this method for each message.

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