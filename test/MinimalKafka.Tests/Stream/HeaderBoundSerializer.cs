using System.Text;
using Confluent.Kafka;
using MinimalKafka.Serialization;

namespace MinimalKafka.Tests.Stream;

internal sealed record HeaderText(string Text);

// A serializer that can only read a value back together with the exact headers it was written with.
internal sealed class HeaderBoundSerializer : IKafkaSerializer
{
    public string Format => "json";

    internal static Headers CreateHeaders()
    {
        var headers = new Headers
        {
            { "schema", [0, 0xFF, 0x80] },
            { "schema", [1] },
            { "empty", null }
        };
        return headers;
    }

    public Task<byte[]> SerializeAsync(object value, string topic, KafkaHeaders headers, CancellationToken cancellationToken)
    {
        foreach (var header in CreateHeaders())
        {
            headers.AsConfluentHeaders().Add(header.Key, header.GetValueBytes());
        }

        return Task.FromResult(Encoding.UTF8.GetBytes(((HeaderText)value).Text));
    }

    public Task<object?> DeserializeAsync(byte[] data, Type type, string topic, KafkaHeaders headers, CancellationToken cancellationToken)
    {
        var actual = headers.AsConfluentHeaders().Select(Describe);
        var expected = CreateHeaders().Select(Describe);
        return actual.SequenceEqual(expected)
            ? Task.FromResult<object?>(new HeaderText(Encoding.UTF8.GetString(data)))
            : throw new InvalidOperationException("Headers were not preserved.");

        static string Describe(IHeader header) =>
            $"{header.Key}={(header.GetValueBytes() is { } bytes ? Convert.ToHexString(bytes) : "null")}";
    }
}