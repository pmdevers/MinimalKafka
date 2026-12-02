using Examples.Domain;
using Examples.Features.Streams;
using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Producing;
using System.ComponentModel.DataAnnotations;

namespace Examples.Features.Aggregates;

public static class ChangeUsername
{
    public const string Route = "/users/{userId}/change-username";

    public record ChangeUsernameRequest([Required] string NewUsername);

    public static async Task<IResult> HandleAsync(
        [FromServices] IKafkaProducer producer,
        [FromRoute] string userId,
        [FromBody] ChangeUsernameRequest request
        )
    {
        await producer.ProduceAsync(StreamTopics.UserEvents, userId, new UserNameChanged(request.NewUsername));
        return Results.Accepted();
    }
}
