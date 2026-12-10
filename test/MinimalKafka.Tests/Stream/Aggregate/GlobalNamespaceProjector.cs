using MinimalKafka.Stream.Aggregate;
using MinimalKafka.Tests.Stream.Aggregate;

[AggregateProjector<string, int>]
internal partial class GlobalNamespaceProjector
{
    public static ApplyResults<int> Apply(int current, Increment value) =>
        value.Amount < 0 ? ApplyResults<int>.Fail("Negative increment") : ApplyResults<int>.Ok(current + value.Amount);
}
