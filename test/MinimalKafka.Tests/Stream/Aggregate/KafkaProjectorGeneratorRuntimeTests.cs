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
        TestUserProjector projector = new();
        var createdContext = CreateContext(nameof(TestUserCreated), JsonSerializer.SerializeToUtf8Bytes(new TestUserCreated("u-1", "pat")));
        var renamedContext = CreateContext(nameof(TestUserNameChanged), JsonSerializer.SerializeToUtf8Bytes(new TestUserNameChanged("u-1", "sam")));

        var created = await projector.ApplyAsync(createdContext, "u-1", null, CancellationToken.None);
        var renamed = await projector.ApplyAsync(renamedContext, "u-1", created.State, CancellationToken.None);

        created.Success.Should().BeTrue();
        created.State.Should().Be(new TestUser("u-1", "pat"));
        renamed.Success.Should().BeTrue();
        renamed.State.Should().Be(new TestUser("u-1", "sam"));
    }

    [Fact]
    public async Task GeneratedApply_ShouldFailForUnhandledEventType()
    {
        var projector = new TestUserProjector();

        var result = await projector.ApplyAsync(CreateContext("Unknown", []), "u-2", new TestUser("u-2", "alex"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.State.Should().BeNull();
        result.Message.Should().Be("Unhandled event type 'Unknown' for projector 'TestUserProjector'");
    }

    [Fact]
    public async Task GeneratedApply_ShouldRejectInvalidPayload()
    {
        TestUserProjector projector = new();

        var act = () => projector.ApplyAsync(CreateContext(nameof(TestUserCreated), "[]"u8.ToArray()), "u-1", null, CancellationToken.None);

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
        TestUserProjector projector = new();

        var result = await projector.ApplyAsync(CreateContext(null, []), "u-1", null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain(AggregateHeaders.EventTypeHeaderName);
    }

    [Fact]
    public async Task GeneratedApply_ShouldRejectNullPayload()
    {
        TestUserProjector projector = new();

        var act = () => projector.ApplyAsync(CreateContext(nameof(TestUserCreated), null), "u-1", null, CancellationToken.None);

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

    [Fact]
    public async Task GeneratedApply_ShouldPassKafkaContextToHandlers()
    {
        CounterProjector projector = new();

        var contextResult = await projector.ApplyAsync(
            CreateContext(nameof(ContextIncrement), JsonSerializer.SerializeToUtf8Bytes(new ContextIncrement(2))),
            Guid.Empty, 3, CancellationToken.None);
        var keyedContextResult = await projector.ApplyAsync(
            CreateContext(nameof(KeyedContextIncrement), JsonSerializer.SerializeToUtf8Bytes(new KeyedContextIncrement(2))),
            Guid.Empty, 3, CancellationToken.None);

        contextResult.State.Should().Be(15);
        keyedContextResult.State.Should().Be(25);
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

[AggregateProjector<string, TestUser>]
public partial class TestUserProjector
{
    public static ApplyResults<TestUser> Apply(TestUser current, TestUserCreated @event)
    {
        return ApplyResults<TestUser>.Ok(new TestUser(@event.UserId, @event.Name));
    }

    public static ApplyResults<TestUser> Apply(TestUser current, TestUserNameChanged @event)
    {
        return ApplyResults<TestUser>.Ok(current with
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

    public static ApplyResults<int> Apply(int current, ContextIncrement value, KafkaContext context) =>
        ApplyResults<int>.Ok(current + value.Amount + (context.Topic == "events" ? 10 : 0));

    public static ApplyResults<int> Apply(KafkaContext context, Guid key, int current, KeyedContextIncrement value) =>
        ApplyResults<int>.Ok(current + value.Amount + (context.Topic == "events" && key == Guid.Empty ? 20 : 0));
}

public sealed record ContextIncrement(int Amount);
public sealed record KeyedContextIncrement(int Amount);

public sealed record TestUser(string UserId, string Name);
public sealed record TestUserCreated(string UserId, string Name);
public sealed record TestUserNameChanged(string UserId, string Name);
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
