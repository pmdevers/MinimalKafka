using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MinimalKafka.Producing;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;
using System.Text.Json;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class KafkaProjectorGeneratorRuntimeTests
{
    [Fact]
    public async Task GeneratedApply_ShouldDispatchToMatchingEventHandler()
    {
        UserProjector projector = new();
        var createdContext = CreateContext(nameof(UserCreated), JsonSerializer.SerializeToUtf8Bytes(new UserCreated("u-1", "pat")));
        var renamedContext = CreateContext(nameof(UserNameChanged), JsonSerializer.SerializeToUtf8Bytes(new UserNameChanged("u-1", "sam")));

        var created = await projector.ApplyAsync(createdContext, "u-1", null, CancellationToken.None);
        var renamed = await projector.ApplyAsync(renamedContext, "u-1", created.State, CancellationToken.None);

        created.Success.Should().BeTrue();
        created.State.Should().Be(new User("u-1", "pat"));
        renamed.Success.Should().BeTrue();
        renamed.State.Should().Be(new User("u-1", "sam"));
    }

    [Fact]
    public async Task GeneratedApply_ShouldFailForUnhandledEventType()
    {
        var projector = new UserProjector();

        var result = await projector.ApplyAsync(CreateContext("Unknown", []), "u-2", new User("u-2", "alex"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.State.Should().BeNull();
        result.Message.Should().Be("Unhandled event type 'Unknown' for projector 'UserProjector'");
    }

    [Fact]
    public async Task GeneratedApply_ShouldRejectInvalidPayload()
    {
        UserProjector projector = new();

        var act = () => projector.ApplyAsync(CreateContext(nameof(UserCreated), "[]"u8.ToArray()), "u-1", null, CancellationToken.None);

        await act.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public void GeneratedApply_ShouldGenerateForProjectorsInDistinctNamespaces()
    {
        typeof(IAggregateProjector<string, int>).IsAssignableFrom(typeof(global::A.B.Projector)).Should().BeTrue();
        typeof(IAggregateProjector<string, int>).IsAssignableFrom(typeof(global::A_B.Projector)).Should().BeTrue();
    }

    [Fact]
    public async Task GeneratedApply_ShouldEscapeKeywordProjectorNameAndPreserveDisplayName()
    {
        var result = await new @class().ApplyAsync(CreateContext("Unknown", []), "key", 0, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Unhandled event type 'Unknown' for projector 'class'");
    }

    [Fact]
    public async Task GeneratedApply_ShouldFailForMissingEventType()
    {
        UserProjector projector = new();

        var result = await projector.ApplyAsync(CreateContext(null, []), "u-1", null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain(AggregateHeaders.EventTypeHeaderName);
    }

    [Fact]
    public async Task GeneratedApply_ShouldRejectNullPayload()
    {
        UserProjector projector = new();

        var act = () => projector.ApplyAsync(CreateContext(nameof(UserCreated), null), "u-1", null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*payload is null*");
    }

    [Fact]
    public async Task GeneratedApply_ShouldSupportInstanceHandlersAndValueTypeState()
    {
        CounterProjector projector = new();

        var result = await projector.ApplyAsync(CreateContext(nameof(Increment), JsonSerializer.SerializeToUtf8Bytes(new Increment(2))), Guid.Empty, 3, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.State.Should().Be(5);
    }

    [Fact]
    public async Task GeneratedApply_ShouldUseRuntimeNameForGenericEvents()
    {
        CounterProjector projector = new();

        var result = await projector.ApplyAsync(CreateContext(typeof(SetValue<int>).Name, JsonSerializer.SerializeToUtf8Bytes(new SetValue<int>(7))), Guid.Empty, 3, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.State.Should().Be(7);
    }

    [Theory]
    [InlineData(2, true, 5, null)]
    [InlineData(-1, false, 0, "Negative increment")]
    public async Task GeneratedApply_ShouldSupportGlobalNamespaceAndPreserveHandlerResult(int amount, bool success, int state, string? message)
    {
        global::GlobalNamespaceProjector projector = new();
        var context = CreateContext(nameof(Increment), JsonSerializer.SerializeToUtf8Bytes(new Increment(amount)));

        var result = await projector.ApplyAsync(context, "key", 3, CancellationToken.None);

        result.Success.Should().Be(success);
        result.State.Should().Be(state);
        result.Message.Should().Be(message);
    }

    private static KafkaContext CreateContext(string? eventType, byte[]? payload)
    {
        var options = Options.Create(new SerializationOptions());
        var services = new ServiceCollection()
            .AddSingleton<IKafkaSerializerRegistry>(new MessageSerializerRegistry([new JsonMessageSerializer(options)], options))
            .BuildServiceProvider();
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]> { Topic = "events", Message = new Message<byte[], byte[]> { Headers = [], Value = payload! } },
            Substitute.For<IKafkaProducer>(), services, CancellationToken.None);
        if (eventType is not null)
        {
            context.Headers.Set(AggregateHeaders.EventTypeHeaderName, eventType);
        }
        return context;
    }
}

[AggregateProjector<string, User>]
public partial class UserProjector
{
    public static ApplyResults<User> Apply(User current, UserCreated @event)
    {
        return ApplyResults<User>.Ok(new User(@event.UserId, @event.Name));
    }

    public static ApplyResults<User> Apply(User current, UserNameChanged @event)
    {
        return ApplyResults<User>.Ok(current with
        {
            Name = @event.Name
        });
    }
}

[AggregateProjector<Guid, int>]
public partial class CounterProjector
{
    public static ApplyResults<int> Apply(int current, Increment value) => ApplyResults<int>.Ok(current + value.Amount);

    public static ApplyResults<int> Apply(int current, SetValue<int> value) => ApplyResults<int>.Ok(value.Value);
}

public sealed record User(string UserId, string Name);
public sealed record UserCreated(string UserId, string Name);
public sealed record UserNameChanged(string UserId, string Name);
public sealed record Increment(int Amount);
public sealed record SetValue<T>(T Value);

[AggregateProjector<string, int>]
public partial class PartialProjector
{
    public static ApplyResults<int> Apply(int current, PartialEvent value) => ApplyResults<int>.Ok(current + value.Amount);
}

[System.Diagnostics.DebuggerDisplay("Partial projector")]
public partial class PartialProjector;

public sealed record PartialEvent(int Amount);

[AggregateProjector<string, int>]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "Needed for unittests")]
public partial class @class
{
    public static ApplyResults<int> Apply(int current, KeywordEvent value) => ApplyResults<int>.Ok(current + value.Amount);
}

public sealed record KeywordEvent(int Amount);
