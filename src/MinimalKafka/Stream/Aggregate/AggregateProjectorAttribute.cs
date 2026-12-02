namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Marks a partial class for generation of an aggregate event dispatcher.
/// </summary>
/// <remarks>
/// Define static or instance <c>Apply</c> handlers returning <see cref="ApplyResults{TState}"/> and accepting the current
/// state and an event. Event type names must be unique within the projector. The generated partial class implements
/// <see cref="IAggregateProjector{TState}"/> and deserializes the payload as the type named in
/// <see cref="AggregateHeaders.EventTypeHeaderName"/> before calling its handler.
/// </remarks>
/// <typeparam name="TState">The state type used by the projector and its handlers.</typeparam>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2326:Unused type parameters should be removed", Justification = "The source generator uses the attribute's state type.")]
public sealed class AggregateProjectorAttribute<TState> : Attribute
{
}
