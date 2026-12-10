namespace A.B
{
    [global::MinimalKafka.Stream.Aggregate.AggregateProjector<string, int>]
    public partial class Projector
    {
        public static global::MinimalKafka.Stream.Aggregate.ApplyResults<int> Apply(int current, Event value) =>
            global::MinimalKafka.Stream.Aggregate.ApplyResults<int>.Ok(current + value.Amount);
    }

    public sealed record Event(int Amount);
}

namespace A_B
{
    [global::MinimalKafka.Stream.Aggregate.AggregateProjector<string, int>]
    public partial class Projector
    {
        public static global::MinimalKafka.Stream.Aggregate.ApplyResults<int> Apply(int current, Event value) =>
            global::MinimalKafka.Stream.Aggregate.ApplyResults<int>.Ok(current + value.Amount);
    }

    public sealed record Event(int Amount);
}
