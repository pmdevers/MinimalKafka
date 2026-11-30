using Confluent.Kafka;
using Microsoft.Extensions.Options;
using MinimalKafka.Aggregates.Projections;
using MinimalKafka.Producing;

namespace MinimalKafka.Tests;

public class AggregateProjectionTests
{
    private readonly IAggregateStateStore<string, int> _store = Substitute.For<IAggregateStateStore<string, int>>();
    private readonly IEventApplier<int> _applier = Substitute.For<IEventApplier<int>>();
    private readonly IKafkaProducer _producer = Substitute.For<IKafkaProducer>();

    private AggregateProcessor<string, string, int> Create(bool createMissing = true) =>
        new(_store, _applier, Options.Create(new ProjectionOptions
        {
            StateTopic = "state",
            ErrorTopic = "errors",
            CreateMissingState = createMissing
        }));

    [Fact]
    public async Task Success_SavesAndPublishesState()
    {
        _store.Load("1", Arg.Any<CancellationToken>()).Returns((StoredAggregate<int>?)null);
        _applier.Apply(default, "evt").Returns(ApplyResult<int>.Ok(5));

        await Create().Process(_producer, "1", "evt", 10);

        await _store.Received(1).Save("1", 5, 10, Arg.Any<CancellationToken>());
        await _producer.Received(1).ProduceAsync("state", "1", 5, null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Failure_PublishesErrorAndDoesNotSave()
    {
        _store.Load("1", Arg.Any<CancellationToken>()).Returns(new StoredAggregate<int>(1, 3));
        _applier.Apply(1, "evt").Returns(ApplyResult<int>.Fail("nope"));

        await Create().Process(_producer, "1", "evt", 4);

        await _store.DidNotReceiveWithAnyArgs().Save(default!, default, default, default);
        await _producer.Received(1).ProduceAsync(
            "errors", "1",
            Arg.Is<AggregateError>(e => e.Reason == "nope" && e.Offset == 4 && e.EventType == "String"),
            null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AlreadyProcessedOffset_IsSkipped()
    {
        _store.Load("1", Arg.Any<CancellationToken>()).Returns(new StoredAggregate<int>(1, 10));

        await Create().Process(_producer, "1", "evt", 10);

        _applier.DidNotReceiveWithAnyArgs().Apply(default, default!);
        await _producer.DidNotReceiveWithAnyArgs().ProduceAsync<string, int>(default!, default!, default);
    }

    [Fact]
    public async Task MissingState_WhenCreationDisabled_PublishesError()
    {
        _store.Load("1", Arg.Any<CancellationToken>()).Returns((StoredAggregate<int>?)null);

        await Create(createMissing: false).Process(_producer, "1", "evt", 1);

        _applier.DidNotReceiveWithAnyArgs().Apply(default, default!);
        await _producer.Received(1).ProduceAsync(
            "errors", "1", Arg.Any<AggregateError>(), null, null, Arg.Any<CancellationToken>());
    }
}
