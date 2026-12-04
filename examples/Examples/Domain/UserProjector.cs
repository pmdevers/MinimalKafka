using MinimalKafka.Stream.Aggregate;

namespace Examples.Domain;

[AggregateProjector<User>]
public partial class UserProjector
{
    public static ApplyResults<User> Apply(User? current, UserCreated @event)
    {
        if (current is null)
        {
            return new User()
            {
                UserId = @event.UserId,
                Name = @event.Name
            };
        }
        else
        {
            return ApplyResults<User>.Fail("User already exists.");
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

public sealed record UserCreated(string UserId, string Name);
public sealed record UserNameChanged(string Name);
public sealed record UserPasswordChanged(string PasswordHash);