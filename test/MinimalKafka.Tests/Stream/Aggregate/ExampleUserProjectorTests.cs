using Examples.Domain;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class ExampleUserProjectorTests
{
    [Fact]
    public void NameChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = Examples.Domain.UserProjector.Apply(null, new Examples.Domain.UserNameChanged("new name"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void PasswordChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = Examples.Domain.UserProjector.Apply(null, new UserPasswordChanged("new hash"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void NameChange_ShouldUpdateOnlyName()
    {
        var original = new Examples.Domain.User { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = Examples.Domain.UserProjector.Apply(original, new Examples.Domain.UserNameChanged("new name"));

        Assert.True(result.Success);
        Assert.Equal(new Examples.Domain.User { UserId = "user-1", Name = "new name", PasswordHash = "old hash" }, result.State);
        Assert.Equal("old name", original.Name);
    }

    [Fact]
    public void PasswordChange_ShouldUpdateOnlyPasswordHash()
    {
        var original = new Examples.Domain.User { UserId = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = Examples.Domain.UserProjector.Apply(original, new UserPasswordChanged("new hash"));

        Assert.True(result.Success);
        Assert.Equal(new Examples.Domain.User { UserId = "user-1", Name = "old name", PasswordHash = "new hash" }, result.State);
        Assert.Equal("old hash", original.PasswordHash);
    }
}
