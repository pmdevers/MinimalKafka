using Examples.Domain;
using MinimalKafka;
using MinimalKafka.Stream.Aggregate;

namespace Examples.Features.Aggregates;

[AggregateProjector<string, User>]
public partial class UserProjector
{
    public const string EventsTopic = "user-events";
    public const string StateTopic = "users";
    public const string ErrorTopic = "user-errors";

    public static ApplyResults<User> Apply(KafkaContext context, string key, User? current, UserCreated @event)
    {
        if (current is null)
        {
            return new User()
            {
                UserId = key,
                Name = @event.Name
            };
        }
        else
        {
            return ApplyResults<User>.Fail($"User already exists. {context.Offset}");
        }
    }

    public static ApplyResults<User> Apply(User? current, UserNameChanged @event)
    {
        if (current is null)
        {
            return ApplyResults<User>.Fail("User does not exist.");
        }

        return current with
        {
            Name = @event.Name
        };
    }

    public static ApplyResults<User> Apply(User? current, UserPasswordChanged @event)
    {
        if (current is null)
        {
            return ApplyResults<User>.Fail("User does not exist.");
        }

        return current with
        {
            PasswordHash = @event.PasswordHash
        };
    }
}

public sealed record UserCreated(string Name);
public sealed record UserNameChanged(string Name);
public sealed record UserPasswordChanged(string PasswordHash);