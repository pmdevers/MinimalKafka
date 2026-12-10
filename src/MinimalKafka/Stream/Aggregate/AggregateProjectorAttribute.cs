namespace MinimalKafka.Stream.Aggregate;

/// <summary>Marks a projector for generation of an event dispatcher and typed topic mapping.</summary>
/// <remarks>Handlers may accept the key as their first parameter, followed by the current state and event.</remarks>
/// <typeparam name="TKey">The Kafka message key and aggregate store key type.</typeparam>
/// <typeparam name="TState">The state type used by the projector and its handlers.</typeparam>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2326:Unused type parameters should be removed", Justification = "The source generator uses the attribute's key and state types.")]
public sealed class AggregateProjectorAttribute<TKey, TState> : Attribute where TKey : notnull
{
}
