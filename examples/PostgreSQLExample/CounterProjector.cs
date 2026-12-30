using MinimalKafka;
using MinimalKafka.Stream.Aggregate;

namespace PostgreSQLExample;

[AggregateProjector<string, Counter>]
public partial class CounterProjector
{
    public const string EventsTopic = "postgres-counter-events";
    public const string StateTopic = "postgres-counter-states";
    public const string ErrorTopic = "postgres-counter-errors";

    public static ApplyResults<Counter> Apply(Counter? current, CounterIncremented @event) =>
        ApplyResults<Counter>.Ok(new Counter(checked((current?.Value ?? 0) + 1)));
}

public sealed record Counter(long Value);

public sealed record CounterIncremented;
