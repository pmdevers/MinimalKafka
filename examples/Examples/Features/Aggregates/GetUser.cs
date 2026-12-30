using Examples.Domain;
using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Stream.Aggregate;

namespace Examples.Features.Aggregates;

public static class GetUser
{
    public const string Route = "/users/{id}";

    public static async Task<IResult> HandleAsync(
        [FromServices] IAggregateStore<string, User> aggregateStore,
        [FromRoute] string id,
        CancellationToken cancellationToken)
    {
        var user = await aggregateStore.LoadAsync(id, cancellationToken);
        if (user is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(new UserResponse(user.State.UserId, user.State.Name));
    }

    public record UserResponse(string Id, string Name);
}
