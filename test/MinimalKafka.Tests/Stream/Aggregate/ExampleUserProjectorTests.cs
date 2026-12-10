using Examples.Domain;
using Examples.Features.Aggregates;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class ExampleUserProjectorTests
{
    [Fact]
    public void NameChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = UserProjector.Apply(null, new UserNameChanged("new name"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("TestUser does not exist.", result.Message);
    }

    [Fact]
    public void PasswordChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = UserProjector.Apply(null, new UserPasswordChanged("new hash"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("TestUser does not exist.", result.Message);
    }

    [Fact]
    public void NameChange_ShouldUpdateOnlyName()
    {
        var original = new User { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = UserProjector.Apply(original, new UserNameChanged("new name"));

        Assert.True(result.Success);
        Assert.Equal(new User { UserId = "user-1", Name = "new name", PasswordHash = "old hash" }, result.State);
        Assert.Equal("old name", original.Name);
    }

    [Fact]
    public void PasswordChange_ShouldUpdateOnlyPasswordHash()
    {
        var original = new User { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = UserProjector.Apply(original, new UserPasswordChanged("new hash"));

        Assert.True(result.Success);
        Assert.Equal(new User { UserId = "user-1", Name = "old name", PasswordHash = "new hash" }, result.State);
        Assert.Equal("old hash", original.PasswordHash);
    }
}
