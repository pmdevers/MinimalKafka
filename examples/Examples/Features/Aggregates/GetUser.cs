using Examples.Domain;
using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Stream.Aggregate;

namespace Examples.Features.Aggregates;

public static class GetUser
{
    public const string Route = "/users/{id}";

    public static async Task<IResult> HandleAsync(
        [FromServices] IAggregateStore<Guid, User> aggregateStore,
        [FromRoute] Guid id,
        CancellationToken cancellationToken)
    {
        var user = await aggregateStore.LoadAsync(id, cancellationToken);
        if (user is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(new UserResponse(user.State.Id, user.State.Name, user.State.Email));
    }

    public record UserResponse(Guid Id, string Name, string Email);
}
