using MinimalKafka.Stream;

namespace MinimalKafka.Tests;

public class StreamTaskIdTests
{
    [Fact]
    public void Constructor_ShouldPreserveTopologyAndPartition()
    {
        var taskId = new StreamTaskId("topology-1", 3);

        Assert.Equal("topology-1", taskId.TopologyId);
        Assert.Equal(3, taskId.Partition);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_ShouldRejectInvalidTopologyId(string topologyId)
    {
        Assert.Throws<ArgumentException>(() => new StreamTaskId(topologyId, 0));
    }

    [Fact]
    public void Constructor_ShouldRejectNegativePartition()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamTaskId("topology-1", -1));
    }
}
