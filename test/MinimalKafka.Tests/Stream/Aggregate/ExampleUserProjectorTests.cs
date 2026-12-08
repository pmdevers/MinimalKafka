using ExampleUser = Examples.Domain.User;
using ExampleUserProjector = Examples.Features.Aggregates.UserProjector;
using ExampleUserNameChanged = Examples.Features.Aggregates.UserNameChanged;
using ExampleUserPasswordChanged = Examples.Features.Aggregates.UserPasswordChanged;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class ExampleUserProjectorTests
{
    [Fact]
    public void NameChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = ExampleUserProjector.Apply("user-1", null, new ExampleUserNameChanged("new name"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void PasswordChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = ExampleUserProjector.Apply("user-1", null, new ExampleUserPasswordChanged("new hash"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void NameChange_ShouldUpdateOnlyName()
    {
        var original = new ExampleUser { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = ExampleUserProjector.Apply("user-1", original, new ExampleUserNameChanged("new name"));

        Assert.True(result.Success);
        Assert.Equal(new ExampleUser { UserId = "user-1", Name = "new name", PasswordHash = "old hash" }, result.State);
        Assert.Equal("old name", original.Name);
    }

    [Fact]
    public void PasswordChange_ShouldUpdateOnlyPasswordHash()
    {
        var original = new ExampleUser { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = ExampleUserProjector.Apply("user-1", original, new ExampleUserPasswordChanged("new hash"));

        Assert.True(result.Success);
        Assert.Equal(new ExampleUser { UserId = "user-1", Name = "old name", PasswordHash = "new hash" }, result.State);
        Assert.Equal("old hash", original.PasswordHash);
    }
}
