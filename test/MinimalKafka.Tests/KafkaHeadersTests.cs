using Confluent.Kafka;
using System.Text;

namespace MinimalKafka.Tests;

public class KafkaHeadersTests
{
    [Fact]
    public void CopyConstructor_ShouldPreserveRawHeaderBytes()
    {
        var originalBytes = new byte[] { 0xFF, 0x00, 0xC3 };
        var source = KafkaHeaders.FromConfluent([new Header("binary", originalBytes), new Header("empty", null)]);

        var copy = new KafkaHeaders(source);
        var copiedHeaders = copy.AsConfluentHeaders();

        Assert.Equal(originalBytes, copiedHeaders.Single(header => header.Key == "binary").GetValueBytes());
        Assert.Null(copiedHeaders.Single(header => header.Key == "empty").GetValueBytes());
    }

    [Fact]
    public void PairConstructor_ShouldEncodeStringValuesAsUtf8()
    {
        var headers = new KafkaHeaders([new KeyValuePair<string, string?>("text", "café")]);

        Assert.Equal(Encoding.UTF8.GetBytes("café"), headers.AsConfluentHeaders().Single().GetValueBytes());
    }
}
