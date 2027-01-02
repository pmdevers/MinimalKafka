using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Runtime;

public sealed class TopologyTestDriverTests
{
    [Fact]
    public async Task BranchTopology_RoutesMessagesAndRejectsUnassignedPartitions()
    {
        using var driver = new TopologyTestDriver(app =>
            app.MapStream<string, RoutedMessage>("input")
                .Branch(branches =>
                {
                    branches.Branch((_, message) => message.Priority).To("priority-output");
                    branches.DefaultBranch("standard-output");
                }));
        var inputPartition = new TopicPartition("input", new Partition(0));
        driver.Assign(inputPartition);

        await driver.ProcessAsync("input", 0, "priority-key", new RoutedMessage("priority", true));
        await driver.ProcessAsync("input", 0, "standard-key", new RoutedMessage("standard", false));
        var unassigned = await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("input", 1, "unassigned-key", new RoutedMessage("rejected", true)));
        Assert.Contains("not assigned and ready", unassigned.Message);
        driver.Assign(new TopicPartition("unknown", new Partition(0)));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("unknown", 0, "key", new RoutedMessage("rejected", true)));

        Assert.Collection(
            driver.ProducedMessages,
            message =>
            {
                Assert.Equal("priority-output", message.Topic);
                Assert.Equal("priority-key", message.Key);
                Assert.Equal(new RoutedMessage("priority", true), message.Value);
            },
            message =>
            {
                Assert.Equal("standard-output", message.Topic);
                Assert.Equal("standard-key", message.Key);
                Assert.Equal(new RoutedMessage("standard", false), message.Value);
            });
        Assert.True(driver.TaskManager.IsReady(inputPartition));
    }

    [Fact]
    public async Task ProcessingState_IsIsolatedByAssignedPartition()
    {
        using var driver = new TopologyTestDriver(app =>
            app.MapStream<string, StateUpdate>("input")
                .Into(async (context, key, update) =>
                {
                    var state = context.GetTopicStore("counter");
                    var previous = await state.FindByKeyAsync<string, int>(key);
                    await state.AddOrUpdateAsync(key, previous + update.Amount);
                }));
        var partitionZero = new TopicPartition("input", new Partition(0));
        var partitionOne = new TopicPartition("input", new Partition(1));
        driver.Assign(partitionZero, partitionOne);
        var taskZero = new StreamTaskId(driver.TopologyId, 0);
        var taskOne = new StreamTaskId(driver.TopologyId, 1);

        await driver.ProcessAsync("input", 0, "account", new StateUpdate(3));
        await driver.ProcessAsync("input", 1, "account", new StateUpdate(7));
        await driver.ProcessAsync("input", 0, "account", new StateUpdate(2));

        Assert.Equal(5, await driver.GetStore("counter", taskZero).FindByKeyAsync<string, int>("account"));
        Assert.Equal(7, await driver.GetStore("counter", taskOne).FindByKeyAsync<string, int>("account"));
        Assert.Empty(driver.ProducedMessages);
    }

    [Fact]
    public async Task Tombstone_DeletesTaskStateAndSkipsProcessor()
    {
        var processorCalls = 0;
        using var driver = new TopologyTestDriver(app =>
            app.MapStream<string, string>("input")
                .Into((_, _, _) =>
                {
                    processorCalls++;
                    return Task.CompletedTask;
                }));
        var partition = new TopicPartition("input", new Partition(0));
        driver.Assign(partition);
        var taskId = new StreamTaskId(driver.TopologyId, 0);
        var state = driver.GetStore("input", taskId);

        await driver.ProcessAsync("input", 0, "key", "value");
        Assert.Equal("value", await state.FindByKeyAsync<string, string>("key"));
        Assert.Equal(1, processorCalls);

        await driver.ProcessTombstoneAsync("input", 0, "key");

        Assert.Null(await state.FindByKeyAsync<string, string>("key"));
        Assert.Equal(1, processorCalls);
    }

    [Fact]
    public async Task HandlerFailure_DoesNotDeactivateTask_AndReleaseStopsProcessingUntilReassigned()
    {
        var attempts = 0;
        var observedTaskIds = new List<StreamTaskId?>();
        using var driver = new TopologyTestDriver(app =>
            app.MapStream<string, StateUpdate>("input")
                .Into((context, _, _) =>
                {
                    observedTaskIds.Add(context.KafkaContext.StreamTaskId);
                    if (++attempts == 1)
                    {
                        throw new InvalidOperationException("expected handler failure");
                    }

                    return Task.CompletedTask;
                }));
        var partition = new TopicPartition("input", new Partition(2));
        driver.Assign(partition);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("input", 2, "key", new StateUpdate(1)));
        Assert.Equal("expected handler failure", exception.Message);
        Assert.Null(driver.LastContext!.StreamTaskId);

        await driver.ProcessAsync("input", 2, "key", new StateUpdate(1));
        Assert.Equal(new StreamTaskId(driver.TopologyId, 2), observedTaskIds[0]);
        Assert.Equal(new StreamTaskId(driver.TopologyId, 2), observedTaskIds[1]);
        Assert.True(driver.TaskManager.IsReady(partition));

        driver.Release(partition);
        Assert.False(driver.TaskManager.IsReady(partition));
        Assert.Equal(0, driver.TaskManager.TaskCount);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("input", 2, "key", new StateUpdate(1)));
        Assert.Equal(2, attempts);

        driver.Assign(partition);
        await driver.ProcessAsync("input", 2, "key", new StateUpdate(1));
        Assert.Equal(3, attempts);
    }

    private sealed record RoutedMessage(string Id, bool Priority);

    private sealed record StateUpdate(int Amount);
}
