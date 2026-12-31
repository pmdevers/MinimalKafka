using Examples.Domain;
using Examples.Features.Aggregates;
using MinimalKafka.Producing;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class ExampleUserProjectorTests
{
    [Fact]
    public void NameChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = UserProjector.Apply(null, new UserNameChanged("new name"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void PasswordChange_ShouldFailWhenUserDoesNotExist()
    {
        var result = UserProjector.Apply(null, new UserPasswordChanged("new hash"));

        Assert.False(result.Success);
        Assert.Null(result.State);
        Assert.Equal("User does not exist.", result.Message);
    }

    [Fact]
    public void NameChange_ShouldUpdateOnlyName()
    {
        var original = new User { Id = Guid.NewGuid(), Email = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = UserProjector.Apply(original, new UserNameChanged("new name"));

        Assert.True(result.Success);
        Assert.Equal(new User { Id = original.Id, Email = "user-1", Name = "new name", PasswordHash = "old hash" }, result.State);
        Assert.Equal("old name", original.Name);
    }

    [Fact]
    public void PasswordChange_ShouldUpdateOnlyPasswordHash()
    {
        var original = new User { Id = Guid.NewGuid(), Email = "user-1", Name = "old name", PasswordHash = "old hash" };

        var result = UserProjector.Apply(original, new UserPasswordChanged("new hash"));

        Assert.True(result.Success);
        Assert.Equal(new User { Id = original.Id, Email = "user-1", Name = "old name", PasswordHash = "new hash" }, result.State);
        Assert.Equal("old hash", original.PasswordHash);
    }

    [Fact]
    public async Task CreateUser_UsesSameKeyForSameEmail()
    {
        var keys = new List<Guid>();
        var producer = Substitute.For<IKafkaProducer>();
        producer.When(x => x.ProduceAsync(UserProjector.EventsTopic, Arg.Any<Guid>(), Arg.Any<UserCreated>(),
                Arg.Any<KafkaHeaders>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => keys.Add(call.ArgAt<Guid>(1)));

        await CreateUser.HandleAsync(producer, new("pat@example.com", "Pat"), CancellationToken.None);
        await CreateUser.HandleAsync(producer, new(" Pat@Example.COM ", "Other"), CancellationToken.None);
        await CreateUser.HandleAsync(producer, new("sam@example.com", "Sam"), CancellationToken.None);

        Assert.Equal(3, keys.Count);
        Assert.Equal(keys[0], keys[1]);
        Assert.NotEqual(keys[0], keys[2]);
    }
}
