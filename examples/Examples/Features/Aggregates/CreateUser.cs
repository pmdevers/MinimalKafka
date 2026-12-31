using Microsoft.AspNetCore.Mvc;
using MinimalKafka.Producing;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace Examples.Features.Aggregates;
public static class CreateUser
{
    public const string Route = "/users";
    public record Request([Required, EmailAddress] string Email, string Name);

    public static async Task<IResult> HandleAsync(
        [FromServices] IKafkaProducer producer,
        [FromBody] Request request,
        CancellationToken cancellationToken)
    {
        var email = NormalizeEmail(request.Email);
        var @event = new UserCreated(request.Name, email);
        var userId = UserIdFor(email);

        await producer.ProduceAsync(
            topic: UserProjector.EventsTopic,
            key: userId,
            value: @event,
            cancellationToken: cancellationToken);

        return Results.Accepted($"/users/{userId}", userId);
    }

    // The same email always gives the same aggregate key, so UserProjector rejects a second registration.
    private static Guid UserIdFor(string email) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(email)).AsSpan(0, 16));

    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
}
