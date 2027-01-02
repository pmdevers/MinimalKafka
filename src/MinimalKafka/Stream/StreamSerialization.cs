using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Serialization;
using System.Text;

namespace MinimalKafka.Stream;

internal static class StreamSerialization
{
    public static async Task<T?> DeserializeAsync<T>(
        IServiceProvider services,
        byte[]? data,
        string topic,
        KafkaHeaders headers,
        string? format,
        CancellationToken cancellationToken)
    {
        if (data is null)
        {
            return default;
        }

        var value = await DeserializeAsync(services, data, typeof(T), topic, headers, format, cancellationToken)
            .ConfigureAwait(false);
        if (value is null)
        {
            return default;
        }

        return value is T typed
            ? typed
            : throw new InvalidOperationException(
                $"Deserialized value for topic '{topic}' is '{value.GetType()}' but '{typeof(T)}' was expected.");
    }

    public static Task<object?> DeserializeAsync(
        IServiceProvider services,
        byte[] data,
        Type type,
        string topic,
        KafkaHeaders headers,
        string? format,
        CancellationToken cancellationToken)
    {
        if (type == typeof(byte[]))
        {
            return Task.FromResult<object?>(data);
        }

        if (type == typeof(string))
        {
            return Task.FromResult<object?>(Encoding.UTF8.GetString(data));
        }

        var serializer = services.GetRequiredService<IKafkaSerializerRegistry>().Get(format);
        return serializer.DeserializeAsync(data, type, topic, headers, cancellationToken);
    }

    public static Task<byte[]> SerializeAsync<T>(
        IServiceProvider services,
        string topic,
        T value,
        KafkaHeaders headers,
        string? format,
        CancellationToken cancellationToken)
    {
        return value switch
        {
            byte[] bytes => Task.FromResult(bytes),
            string text => Task.FromResult(Encoding.UTF8.GetBytes(text)),
            _ => services.GetRequiredService<IKafkaSerializerRegistry>()
                .Get(format)
                .SerializeAsync(value!, topic, headers, cancellationToken)
        };
    }
}
