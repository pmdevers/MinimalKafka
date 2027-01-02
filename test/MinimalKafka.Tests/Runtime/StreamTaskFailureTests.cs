using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Runtime;

public sealed class StreamTaskFailureTests
{
    [Fact]
    public async Task SynchronousHandlerFailure_WaitsForOtherHandlersBeforeReturning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new StreamTopologyRegistry();
        var source = new StreamSourceNode("source", "orders", typeof(string), typeof(string));
        StreamTopologyDefinition Topology(ConsumerDelegate handler) => new(
            "topology",
            [source],
            new StreamOperatorNode("processor", StreamOperatorKind.Process, ["source"],
                [new StreamHandlerBinding("source", handler)], []));
        registry.Add(Topology(async _ =>
        {
            started.SetResult();
            await release.Task;
        }));
        registry.Add(Topology(_ => throw new InvalidOperationException("handler failed")));
        var manager = new StreamTaskManager(registry);
        manager.Assign([new TopicPartition("orders", new Partition(0))]);
        var result = new ConsumeResult<byte[], byte[]>
        {
            Topic = "orders",
            Partition = new Partition(0),
            Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = "value"u8.ToArray(), Headers = [] }
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new KafkaContext(result, Substitute.For<IKafkaProducer>(), services, CancellationToken.None);

        var processing = manager.ProcessAsync(result, context);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(processing.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => processing);
        Assert.Equal("handler failed", exception.Message);
        Assert.Null(context.StreamTaskId);
    }
}
