using Examples.Domain;
using Examples.Features.Streams;
using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Producing;

namespace Examples.Features.Aggregates;

public static class CreateUser
{
    public const string Route = "/users";
    public record Request(string UserId, string Name);

    public static async Task<IResult> HandleAsync(
        [FromServices] IKafkaProducer producer,
        [FromBody] Request request,
        CancellationToken cancellationToken)
    {
        var @event = new UserCreated(request.UserId, request.Name);

        await producer.ProduceAsync(
            topic: StreamTopics.UserEvents,
            key: request.UserId,
            value: @event,
            cancellationToken: cancellationToken);

        return Results.Ok();
    }
}
