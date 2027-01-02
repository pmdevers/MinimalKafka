using Confluent.Kafka;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Stream;

public sealed class KafkaTaskChangelogTests
{
    [Theory]
    [InlineData("earliest")]
    [InlineData("latest")]
    public void ReplayConsumer_RejectsOutOfRangeInsteadOfUsingConfiguredReset(string configuredReset)
    {
        var options = new KafkaOptions();
        options.Consumer["auto.offset.reset"] = configuredReset;

        var config = KafkaTaskChangelog.CreateReplayConsumerConfig(options);

        Assert.Equal(AutoOffsetReset.Error, config.AutoOffsetReset);
    }
}
