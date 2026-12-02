namespace MinimalKafka.Stream.Aggregate;

/// <summary>
/// Represents the outcome of applying an operation to a state value, including whether it succeeded, the resulting
/// state, and an optional message.
/// </summary>
/// <remarks>Use the provided factory members to create success and failure results consistently.</remarks>
/// <typeparam name="TState">The type of state returned by the operation.</typeparam>
/// <param name="Success">Indicates whether the operation completed successfully.</param>
/// <param name="State">The resulting state when the operation succeeds; otherwise null.</param>
/// <param name="Message">A message describing the result, typically used for failure details.</param>
public sealed record ApplyResults<TState>(bool Success, TState? State, string? Message)
{
    /// <summary>
    /// Creates a successful apply result with the specified state.
    /// </summary>
    /// <param name="state">The state to include in the successful result.</param>
    /// <returns>An <c>ApplyResults&lt;TState&gt;</c> instance with <c>Success</c> set to <see langword="true"/>, the provided
    /// state, and no error.</returns>
    public static ApplyResults<TState> Ok(TState state) => new(true, state, null);
    /// <summary>
    /// Creates a failed result with the specified error message.
    /// </summary>
    /// <param name="message">The error message that describes the failure.</param>
    /// <returns>An <see cref="ApplyResults{TState}"/> instance representing a failed operation with the default state value and
    /// the specified message.</returns>
    public static ApplyResults<TState> Fail(string message) => new(false, default, message);

    /// <summary>
    /// Converts a state value to a successful apply result.
    /// </summary>
    /// <param name="state">The state value to convert.</param>
    public static implicit operator ApplyResults<TState>(TState state) => Ok(state);
}

