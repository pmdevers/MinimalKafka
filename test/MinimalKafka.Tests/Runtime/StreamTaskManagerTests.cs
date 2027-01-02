using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Runtime;

public sealed class StreamTaskManagerTests
{
    [Fact]
    public async Task AssignReleaseAndReassign_KeepOneTaskForMatchingTopologyPartition()
    {
        var topologyRegistry = new StreamTopologyRegistry();
        var calls = new List<(string Topic, StreamTaskId? TaskId)>();
        var duplicateDefinitionCalls = 0;
        var topology = new StreamTopologyDefinition(
            "join-topology",
            [
                new StreamSourceNode("left", "left-topic", typeof(string), typeof(string)),
                new StreamSourceNode("right", "right-topic", typeof(string), typeof(string))
            ],
            new StreamOperatorNode(
                "join",
                StreamOperatorKind.KeyJoin,
                ["left", "right"],
                [
                    new StreamHandlerBinding("left", context =>
                    {
                        calls.Add((context.Topic, context.StreamTaskId));
                        return Task.CompletedTask;
                    }),
                    new StreamHandlerBinding("right", context =>
                    {
                        calls.Add((context.Topic, context.StreamTaskId));
                        return Task.CompletedTask;
                    })
                ],
                []));
        topologyRegistry.Add(topology);
        topologyRegistry.Add(topology with
        {
            Operator = topology.Operator with
            {
                Handlers =
                [
                    new StreamHandlerBinding("left", context =>
                    {
                        Assert.Equal(new StreamTaskId("join-topology", 4), context.StreamTaskId);
                        duplicateDefinitionCalls++;
                        return Task.CompletedTask;
                    }),
                    new StreamHandlerBinding("right", context =>
                    {
                        Assert.Equal(new StreamTaskId("join-topology", 4), context.StreamTaskId);
                        duplicateDefinitionCalls++;
                        return Task.CompletedTask;
                    })
                ]
            }
        });

        var manager = new StreamTaskManager(topologyRegistry);
        var left = new TopicPartition("left-topic", new Partition(4));
        var right = new TopicPartition("right-topic", new Partition(4));
        manager.Assign([left, right]);

        Assert.Equal(1, manager.TaskCount);
        Assert.True(manager.HasSource("left-topic"));
        await ProcessAsync(manager, left);
        await ProcessAsync(manager, right);
        Assert.Collection(
            calls,
            call => Assert.Equal(("left-topic", new StreamTaskId("join-topology", 4)), call),
            call => Assert.Equal(("right-topic", new StreamTaskId("join-topology", 4)), call));
        Assert.Equal(2, duplicateDefinitionCalls);

        manager.Release([left]);
        Assert.Equal(0, manager.TaskCount);
        Assert.False(manager.IsReady(right));
        await ProcessAsync(manager, left);
        await ProcessAsync(manager, right);
        Assert.Equal(2, calls.Count);
        Assert.Equal(2, duplicateDefinitionCalls);

        manager.Assign([left]);
        Assert.Equal(1, manager.TaskCount);
        await ProcessAsync(manager, left);
        Assert.Equal(3, calls.Count);
        Assert.Equal(3, duplicateDefinitionCalls);

        manager.CloseAll();
        Assert.Equal(0, manager.TaskCount);
    }

    [Fact]
    public void Assign_CreatesJoinTaskOnlyWhenEverySourceHasThatPartition()
    {
        var topologyRegistry = new StreamTopologyRegistry();
        topologyRegistry.Add(new StreamTopologyDefinition(
            "join-topology",
            [
                new StreamSourceNode("left", "left-topic", typeof(string), typeof(string)),
                new StreamSourceNode("right", "right-topic", typeof(string), typeof(string))
            ],
            new StreamOperatorNode("join", StreamOperatorKind.KeyJoin, ["left", "right"], [], [])));
        var manager = new StreamTaskManager(topologyRegistry);
        var left = new TopicPartition("left-topic", new Partition(0));

        manager.Assign([left, new TopicPartition("right-topic", new Partition(1))]);

        Assert.Equal(0, manager.TaskCount);
        Assert.False(manager.IsReady(left));

        manager.Assign([new TopicPartition("right-topic", new Partition(0))]);

        Assert.Equal(1, manager.TaskCount);
        Assert.True(manager.IsReady(left));
    }

    [Fact]
    public async Task Processing_DoesNotExposeTaskStoreToConcurrentOrdinaryHandler()
    {
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ordinaryFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new StreamTopologyRegistry();
        registry.Add(new StreamTopologyDefinition(
            "topology",
            [new StreamSourceNode("source", "orders", typeof(string), typeof(string))],
            new StreamOperatorNode(
                "processor",
                StreamOperatorKind.Process,
                ["source"],
                [new StreamHandlerBinding("source", async _ =>
                {
                    streamStarted.SetResult();
                    await ordinaryFinished.Task;
                })],
                [])));
        var manager = new StreamTaskManager(registry);
        var partition = new TopicPartition("orders", new Partition(0));
        manager.Assign([partition]);
        var result = new ConsumeResult<byte[], byte[]>
        {
            Topic = partition.Topic,
            Partition = partition.Partition,
            Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = "value"u8.ToArray(), Headers = [] }
        };
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        using var provider = services.BuildServiceProvider();
        var context = new KafkaContext(result, Substitute.For<IKafkaProducer>(), provider, CancellationToken.None);
        InvalidOperationException? ordinaryError = null;

        async Task OrdinaryHandler()
        {
            await streamStarted.Task;
            try
            {
                ordinaryError = Assert.Throws<InvalidOperationException>(() =>
                    new StreamContext(context).GetTopicStore("orders"));
            }
            finally
            {
                ordinaryFinished.SetResult();
            }
        }

        await Task.WhenAll(OrdinaryHandler(), manager.ProcessAsync(result, context));

        Assert.Contains("requires a stream task", ordinaryError!.Message);
        Assert.Null(context.StreamTaskId);
    }

    private static async Task ProcessAsync(StreamTaskManager manager, TopicPartition partition)
    {
        var result = new ConsumeResult<byte[], byte[]>
        {
            Topic = partition.Topic,
            Partition = partition.Partition,
            Offset = new Offset(1),
            Message = new Message<byte[], byte[]>
            {
                Key = "key"u8.ToArray(),
                Value = "value"u8.ToArray(),
                Headers = []
            }
        };
        await using var services = new ServiceCollection().BuildServiceProvider();
        var context = new KafkaContext(
            result,
            Substitute.For<IKafkaProducer>(),
            services,
            CancellationToken.None);

        await manager.ProcessAsync(result, context);

        Assert.Null(context.StreamTaskId);
    }
}