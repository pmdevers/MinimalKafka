using MinimalKafka;
using MinimalKafka.Producing;
using MinimalKafka.Stream.Aggregate;
using PostgreSQLExample;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddMinimalKafka(kafka =>
    kafka.WithPostgreSQL(options =>
    {
        options.ConnectionString = builder.Configuration.GetConnectionString("KafkaStore")
            ?? throw new InvalidOperationException("Set ConnectionStrings:KafkaStore to a PostgreSQL connection string.");
        options.StoreNamespace = "postgresql-counter-example";
    }));

var app = builder.Build();

app.MapProjector<CounterProjector>(options =>
{
    options.EventsTopic = CounterProjector.EventsTopic;
    options.StateTopic = CounterProjector.StateTopic;
    options.ErrorTopic = CounterProjector.ErrorTopic;
});

app.MapPost("/counters/{id}/increments", async (string id, IKafkaProducer producer, CancellationToken cancellationToken) =>
{
    await producer.ProduceAsync(CounterProjector.EventsTopic, id, new CounterIncremented(),
        cancellationToken: cancellationToken);
    return Results.Accepted($"/counters/{Uri.EscapeDataString(id)}");
});

app.MapGet("/counters/{id}", async (string id, IAggregateStore<string, Counter> store, CancellationToken cancellationToken) =>
{
    var snapshot = await store.LoadAsync(id, cancellationToken);
    return snapshot is null
        ? Results.NotFound()
        : Results.Ok(new { Id = id, snapshot.State.Value, snapshot.Revision });
});

await app.RunAsync();
