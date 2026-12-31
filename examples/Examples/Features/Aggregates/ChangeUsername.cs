using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Producing;
using System.ComponentModel.DataAnnotations;

namespace Examples.Features.Aggregates;

public static class ChangeUsername
{
    public const string Route = "/users/{id}/change-username";

    public record ChangeUsernameRequest([Required] string NewUsername);

    public static async Task<IResult> HandleAsync(
        [FromServices] IKafkaProducer producer,
        [FromRoute] Guid id,
        [FromBody] ChangeUsernameRequest request
        )
    {
        await producer.ProduceAsync(UserProjector.EventsTopic, id, new UserNameChanged(request.NewUsername));
        return Results.Accepted();
    }
}
