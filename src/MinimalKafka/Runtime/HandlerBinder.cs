using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel;
using System.Globalization;

namespace MinimalKafka.Runtime;

/// <summary>
/// Reflection-free parameter binding helpers used by source-generated handler interceptors.
/// This type is not intended to be used directly.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class HandlerBinder
{
    /// <summary>Binds the Kafka key to a handler parameter of type <typeparamref name="T"/>.</summary>
    public static async Task<T> BindKeyAsync<T>(KafkaContext context, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(context);
        return (T)(await HandlerAdapter.ConvertKeyAsync(context, typeof(T), parameterName).ConfigureAwait(false))!;
    }

    /// <summary>Binds the Kafka value to a handler parameter of type <typeparamref name="T"/>.</summary>
    public static async Task<T> BindValueAsync<T>(KafkaContext context, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(context);
        return (T)(await HandlerAdapter.ConvertValueAsync(context, typeof(T), parameterName).ConfigureAwait(false))!;
    }

    /// <summary>Resolves a service for a handler parameter.</summary>
    public static T BindService<T>(KafkaContext context, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(context);
        return (T)(context.RequestServices.GetService(typeof(T))
            ?? throw new InvalidOperationException(
                $"Service '{typeof(T).FullName}' required by handler parameter '{parameterName}' is not registered."));
    }

    /// <summary>Binds a header to a string parameter.</summary>
    public static string? BindHeader(KafkaContext context, string headerName, string parameterName, bool nullable)
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = context.Headers.Get(headerName);
        return text is null && !nullable ? throw Missing(parameterName) : text;
    }

    /// <summary>Binds a header to a parsable parameter.</summary>
    public static T BindParsableHeader<T>(KafkaContext context, string headerName, string parameterName)
        where T : IParsable<T>
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = context.Headers.Get(headerName) ?? throw Missing(parameterName);
        return T.Parse(text, CultureInfo.InvariantCulture);
    }

    /// <summary>Binds a header to a nullable parsable parameter.</summary>
    public static T? BindNullableParsableHeader<T>(KafkaContext context, string headerName)
        where T : struct, IParsable<T>
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = context.Headers.Get(headerName);
        return text is null ? null : T.Parse(text, CultureInfo.InvariantCulture);
    }

    /// <summary>Binds a header to an enum parameter.</summary>
    public static T BindEnumHeader<T>(KafkaContext context, string headerName, string parameterName)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = context.Headers.Get(headerName) ?? throw Missing(parameterName);
        return Enum.Parse<T>(text, ignoreCase: true);
    }

    /// <summary>Binds a header to a nullable enum parameter.</summary>
    public static T? BindNullableEnumHeader<T>(KafkaContext context, string headerName)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = context.Headers.Get(headerName);
        return text is null ? null : Enum.Parse<T>(text, ignoreCase: true);
    }

    private static InvalidOperationException Missing(string parameterName) =>
        new($"Kafka data is missing for required handler parameter '{parameterName}'.");
}
