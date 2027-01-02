using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using MinimalKafka.Tests.Runtime;

namespace MinimalKafka.Tests.Stream;

public sealed class StreamWindowingTests
{
    private static readonly TimeSpan _size = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _grace = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Aggregate_UsesEpochAlignedWindows_AndAcceptsOutOfOrderRecordsUntilGraceExpires()
    {
        var results = new List<(long Start, long End, int State)>();
        using var driver = AggregateDriver(results);

        var offset = 0;
        foreach (var (time, value) in new[] { (9_999, 1), (10_000, 2), (1, 4), (14_999, 8), (9_999, 16), (15_000, 32), (2, 64) })
        {
            await driver.ProcessAsync("numbers", 0, "k", value, offset++, timestamp: time);
        }

        // The last record arrives when stream time has reached its window end plus grace, so it is dropped.
        Assert.Equal(
            [(0, 10_000, 1), (10_000, 20_000, 2), (0, 10_000, 5), (10_000, 20_000, 10), (0, 10_000, 21), (10_000, 20_000, 42)],
            results);
        // Only the clock and the open window remain.
        Assert.Equal(2, await CountStateAsync(driver, 0));
    }

    [Fact]
    public async Task Aggregate_IsolatesKeysAndPartitions_KeepsStateAcrossTaskRecreation_AndIgnoresTombstones()
    {
        var results = new List<(long Start, long End, int State)>();
        using var driver = AggregateDriver(results);
        driver.Assign(new TopicPartition("numbers", 1));

        await driver.ProcessAsync("numbers", 0, "a", 1, 0, timestamp: 100_000);
        await driver.ProcessAsync("numbers", 1, "a", 2, 0, timestamp: 1_000);
        await driver.ProcessAsync("numbers", 0, "b", 4, 1, timestamp: 100_000);
        await driver.ProcessTombstoneAsync("numbers", 0, "a", 2);
        driver.Release(new TopicPartition("numbers", 0));
        driver.Assign(new TopicPartition("numbers", 0));
        await driver.ProcessAsync("numbers", 0, "a", 8, 3, timestamp: 1_000);
        await driver.ProcessAsync("numbers", 0, "a", 16, 4, timestamp: 100_001);

        Assert.Equal([1, 2, 4, 17], results.Select(result => result.State));
    }

    [Fact]
    public async Task Aggregate_RetriedOrRedeliveredRecord_IsCountedOnce()
    {
        var states = new List<int>();
        var fail = true;
        using var driver = new TopologyTestDriver(app => app.MapStream<string, int>("numbers")
            .WithTopologyName("sum")
            .Window(_size)
            .Aggregate(() => 0, (sum, value) => sum + value)
            .Into((_, _, sum) =>
            {
                if (fail)
                {
                    fail = false;
                    throw new InvalidOperationException("retry");
                }
                states.Add(sum);
                return Task.CompletedTask;
            }));
        driver.Assign(new TopicPartition("numbers", 0));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("numbers", 0, "k", 3, 0, timestamp: 1));
        Assert.Equal(0, await CountStateAsync(driver, 0));
        await driver.ProcessAsync("numbers", 0, "k", 3, 0, timestamp: 1);
        await driver.ProcessAsync("numbers", 0, "k", 3, 0, timestamp: 1);

        Assert.Equal([3, 3], states);
    }

    [Fact]
    public async Task Aggregate_ExtractorReplacesRecordTimestamp_AndMissingTimestampFails()
    {
        var starts = new List<long>();
        using var extracted = new TopologyTestDriver(app => app.MapStream<string, int>("numbers")
            .WithTopologyName("extracted")
            .Window(_size, timestamp: (_, _, value) => DateTimeOffset.FromUnixTimeMilliseconds(value))
            .Aggregate(() => 0, (count, _) => count + 1)
            .Into((_, window, _) =>
            {
                starts.Add(window.Start.ToUnixTimeMilliseconds());
                return Task.CompletedTask;
            }));
        extracted.Assign(new TopicPartition("numbers", 0));
        await extracted.ProcessAsync("numbers", 0, "k", 25_000, timestamp: 1);
        Assert.Equal([20_000], starts);

        using var missing = AggregateDriver([]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => missing.ProcessAsync("numbers", 0, "k", 1));
        Assert.Contains("no Kafka timestamp", error.Message);
    }

    [Fact]
    public async Task IntervalJoin_IsInclusive_JudgesLatenessPerInput_AndEvictsUnmatchableRecords()
    {
        var pairs = new List<(string Left, string Right)>();
        using var driver = new TopologyTestDriver(app => app.MapStream<string, string>("left")
            .WithTopologyName("join")
            .Join<string, string>("right")
            .OnKey()
            .Within(TimeSpan.FromSeconds(1), grace: TimeSpan.FromMilliseconds(500))
            .Into((_, _, values) =>
            {
                pairs.Add(values);
                return Task.CompletedTask;
            }));
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("left", 0, "k", "a", 0, timestamp: 10_000);
        await driver.ProcessAsync("right", 0, "k", "x", 0, timestamp: 11_000);
        await driver.ProcessAsync("right", 0, "k", "y", 1, timestamp: 11_001);
        await driver.ProcessAsync("right", 0, "k", "late", 2, timestamp: 10_500);
        await driver.ProcessAsync("right", 0, "other", "unmatched", 3, timestamp: 50_000);
        // Far behind the right input, but not behind its own.
        await driver.ProcessAsync("left", 0, "k", "b", 1, timestamp: 10_500);
        await driver.ProcessAsync("left", 0, "k", "b", 1, timestamp: 10_500);
        await driver.ProcessAsync("left", 0, "k", "too-late", 2, timestamp: 9_999);

        Assert.Equal([("a", "x"), ("b", "x"), ("b", "y"), ("b", "x"), ("b", "y")], pairs);
        // The clock, right "k" and right "other"; left records can no longer match and are gone.
        Assert.Equal(3, await CountStateAsync(driver, 0));
    }

    [Fact]
    public async Task IntervalJoin_ExtractorsApplyPerInput_AndOutOfOrderRecordsWithinGraceMatch()
    {
        var pairs = new List<(string Left, string Right)>();
        using var driver = new TopologyTestDriver(app => app.MapStream<string, string>("left")
            .WithTopologyName("join")
            .InnerJoin<string, string>("right")
            .OnKey()
            .Within(
                TimeSpan.Zero,
                grace: TimeSpan.FromSeconds(10),
                leftTimestamp: (_, _, value) => DateTimeOffset.FromUnixTimeSeconds(value.Length),
                rightTimestamp: (_, _, value) => DateTimeOffset.FromUnixTimeSeconds(value.Length + 1))
            .Into((_, values) =>
            {
                pairs.Add(values);
                return Task.CompletedTask;
            }));
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("right", 0, "k", "rrrr", 0);
        await driver.ProcessAsync("right", 0, "k", "r", 1);
        await driver.ProcessAsync("left", 0, "k", "ll", 0);
        await driver.ProcessAsync("left", 0, "k", "lllll", 1);

        Assert.Equal([("ll", "r"), ("lllll", "rrrr")], pairs);
    }

    [Fact]
    public async Task ApprovedFluentChains_CompileAndRun()
    {
        var totals = new List<decimal>();
        var pairs = new List<(string, string)>();
        using var driver = new TopologyTestDriver(app =>
        {
            app.MapStream<string, decimal>("orders")
                .WithTopologyName("totals")
                .Window(_size, grace: _grace)
                .Aggregate(seed: () => 0m, update: (total, order) => total + order)
                .Into((_, _, total) =>
                {
                    totals.Add(total);
                    return Task.CompletedTask;
                });
            app.MapStream<string, string>("left")
                .Join<string, string>("right")
                .OnKey()
                .Within(_size, grace: _grace)
                .Into((_, _, values) =>
                {
                    pairs.Add(values);
                    return Task.CompletedTask;
                });
        });
        driver.Assign(new TopicPartition("orders", 0), new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("orders", 0, "k", 1.5m, 0, timestamp: 1);
        await driver.ProcessAsync("orders", 0, "k", 2m, 1, timestamp: 2);
        await driver.ProcessAsync("left", 0, "k", "a", 0, timestamp: 1);
        await driver.ProcessAsync("right", 0, "k", "x", 0, timestamp: 2);

        Assert.Equal([1.5m, 3.5m], totals);
        Assert.Equal([("a", "x")], pairs);
    }

    [Fact]
    public async Task IntervalJoin_KeepsRecordsAtExpiryBoundary_AndTombstonesDoNotRetractThem()
    {
        var pairs = new List<(string, string)>();
        using var driver = new TopologyTestDriver(app => app.MapStream<string, string>("left")
            .Join<string, string>("right")
            .OnKey()
            .Within(TimeSpan.FromSeconds(1), grace: TimeSpan.FromMilliseconds(500))
            .Into((_, values) =>
            {
                pairs.Add(values);
                return Task.CompletedTask;
            }));
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("right", 0, "k", "x", 0, timestamp: 10_000);
        await driver.ProcessAsync("left", 0, "k", "ahead", 0, timestamp: 11_500);
        await driver.ProcessTombstoneAsync("right", 0, "k", 1);
        await driver.ProcessAsync("left", 0, "k", "boundary", 1, timestamp: 11_000);

        Assert.Equal([("boundary", "x")], pairs);
    }

    [Fact]
    public async Task IntervalJoin_ReplaysBufferedRecordsWithTheirRawHeaders()
    {
        var pairs = new List<(HeaderText, HeaderText)>();
        using var driver = new TopologyTestDriver(
            app => app.MapStream<string, HeaderText>("left")
                .Join<string, HeaderText>("right")
                .OnKey()
                .Within(_size)
                .Into((_, values) =>
                {
                    pairs.Add(values);
                    return Task.CompletedTask;
                }),
            services => services.AddSingleton<IKafkaSerializer, HeaderBoundSerializer>());
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("left", 0, "k", new HeaderText("a"), 0, timestamp: 1);
        await driver.ProcessAsync("right", 0, "k", new HeaderText("x"), 0, timestamp: 2);
        await driver.ProcessAsync("left", 0, "k", new HeaderText("b"), 1, timestamp: 3);

        Assert.Equal([(new("a"), new("x")), (new("b"), new("x"))], pairs);
    }

    [Fact]
    public async Task IntervalJoin_EvictsOnTheEventThatCrossesEachExpiryBoundary()
    {
        using var driver = new TopologyTestDriver(app => app.MapStream<string, string>("left")
            .Join<string, string>("right")
            .OnKey()
            .Within(TimeSpan.FromSeconds(1), grace: TimeSpan.FromMilliseconds(500))
            .Into((_, _) => Task.CompletedTask));
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("right", 0, "first", "x", 0, timestamp: 10_000);
        await driver.ProcessAsync("right", 0, "second", "y", 1, timestamp: 10_001);
        await driver.ProcessAsync("left", 0, "other", "at", 0, timestamp: 11_500);
        // The clock and three buffered keys.
        Assert.Equal(4, await CountStateAsync(driver, 0));
        await driver.ProcessAsync("left", 0, "other", "past-first", 1, timestamp: 11_501);
        Assert.Equal(3, await CountStateAsync(driver, 0));
        await driver.ProcessAsync("left", 0, "other", "past-second", 2, timestamp: 11_502);
        Assert.Equal(2, await CountStateAsync(driver, 0));
    }

    [Fact]
    public async Task WindowPurges_ObserveCancellation_AndRecoverOnRetry()
    {
        using var aggregateCancellation = new CancellationTokenSource();
        using var joinCancellation = new CancellationTokenSource();
        var totals = new List<int>();
        using var driver = new TopologyTestDriver(app =>
        {
            app.MapStream<string, int>("numbers")
                .WithTopologyName("sum")
                .Window(_size)
                .Aggregate(() => 0, (sum, value) => sum + value)
                .Into(async (_, _, total) =>
                {
                    totals.Add(total);
                    if (total == 2)
                    {
                        await aggregateCancellation.CancelAsync();
                    }
                });
            app.MapStream<string, string>("left")
                .Join<string, string>("right")
                .OnKey()
                .Within(TimeSpan.FromSeconds(1))
                .Into((_, _) => joinCancellation.CancelAsync());
        });
        driver.Assign(new TopicPartition("numbers", 0), new TopicPartition("left", 0), new TopicPartition("right", 0));

        // The second record closes the first window, so a scan follows the processor.
        await driver.ProcessAsync("numbers", 0, "k", 1, 0, aggregateCancellation.Token, timestamp: 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => driver.ProcessAsync("numbers", 0, "k", 2, 1, aggregateCancellation.Token, timestamp: 10_000));
        await driver.ProcessAsync("numbers", 0, "k", 2, 1, timestamp: 10_000);
        Assert.Equal([1, 2, 2], totals);

        // The right record matches "k" and expires "old".
        await driver.ProcessAsync("left", 0, "old", "a", 0, timestamp: 1);
        await driver.ProcessAsync("left", 0, "k", "b", 1, timestamp: 5_000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => driver.ProcessAsync("right", 0, "k", "x", 0, joinCancellation.Token, timestamp: 5_000));
    }

    [Fact]
    public async Task WindowState_IgnoresContextMutationsMadeByCallbacks()
    {
        var pairs = new List<(HeaderText, HeaderText)>();
        using var driver = new TopologyTestDriver(
            app => app.MapStream<string, HeaderText>("left")
                .Join<string, HeaderText>("right")
                .OnKey()
                .Within(_size)
                .Into((context, values) =>
                {
                    pairs.Add(values);
                    Mutate(context);
                    return Task.CompletedTask;
                }),
            services => services.AddSingleton<IKafkaSerializer, HeaderBoundSerializer>());
        driver.Assign(new TopicPartition("left", 0), new TopicPartition("right", 0));

        await driver.ProcessAsync("left", 0, "k", new HeaderText("a"), 0, timestamp: 1);
        // Matching runs the processor before this record is buffered.
        await driver.ProcessAsync("right", 0, "k", new HeaderText("x"), 0, timestamp: 2);
        await driver.ProcessAsync("left", 0, "k", new HeaderText("b"), 1, timestamp: 3);
        Assert.Equal([(new("a"), new("x")), (new("b"), new("x"))], pairs);

        using var aggregate = new TopologyTestDriver(app => app.MapStream<string, int>("numbers")
            .WithTopologyName("sum")
            .Window(_size, timestamp: (context, _, value) =>
            {
                context.KafkaContext.Key![0]++;
                return DateTimeOffset.FromUnixTimeMilliseconds(value);
            })
            .Aggregate(() => 0, (count, _) => count + 1)
            .Into((context, _, _) =>
            {
                Mutate(context);
                return Task.CompletedTask;
            }));
        aggregate.Assign(new TopicPartition("numbers", 0));

        // Closing the first window removes it only if its stored key is still the consumed one.
        await aggregate.ProcessAsync("numbers", 0, "k", 1, 0);
        await aggregate.ProcessAsync("numbers", 0, "k", 20_000, 1);
        Assert.Equal(2, await CountStateAsync(aggregate, 0));

        static void Mutate(StreamContext context)
        {
            context.Headers.Add("added", "by-callback");
            context.KafkaContext.Key![0]++;
            context.KafkaContext.Value = [];
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    [InlineData(253_402_300_799_999)] // DateTimeOffset.MaxValue: representable, but its window end is not.
    public async Task Aggregate_RejectsEventTimesOutsideRepresentableRange(long time)
    {
        using var driver = AggregateDriver([]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.ProcessAsync("numbers", 0, "k", 1, timestamp: time));
        Assert.Equal(0, await CountStateAsync(driver, 0));
    }

    [Fact]
    public void WindowedOperators_RejectUnsafeConfiguration()
    {
        Assert.Throws<InvalidOperationException>(() => Build(app => app.MapStream<string, int>("numbers")
            .Window(_size).Aggregate(() => 0, (sum, _) => sum).Into((_, _, _) => Task.CompletedTask)));
        var keyTypes = Assert.Throws<InvalidOperationException>(() => Build(app => app.MapStream<string, int>("numbers")
            .Join<int, int>("others").OnKey().Within(_size).Into((_, _) => Task.CompletedTask)));
        Assert.Contains("same key type", keyTypes.Message);
        var duplicate = Assert.Throws<InvalidOperationException>(() => Build(app =>
        {
            app.MapStream<string, int>("numbers").Join<string, int>("others").OnKey().Within(_size)
                .Into((_, _) => Task.CompletedTask);
            app.MapStream<string, int>("others").Join<string, int>("numbers").OnKey().Within(_grace)
                .Into((_, _) => Task.CompletedTask);
        }));
        Assert.Contains("already registered", duplicate.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(app =>
            app.MapStream<string, int>("numbers").Window(TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(app =>
            app.MapStream<string, int>("numbers").Window(_size, grace: TimeSpan.FromTicks(1))));
        Assert.Throws<InvalidOperationException>(() => Build(app => app.MapStream<string, int>("numbers")
            .WithTopologyName("self").Join<string, int>("numbers").OnKey().Within(_size)
            .Into((_, _) => Task.CompletedTask)));

        static void Build(Action<IApplicationBuilder> configure)
        {
            using var driver = new TopologyTestDriver(configure);
        }
    }

    private static TopologyTestDriver AggregateDriver(List<(long Start, long End, int State)> results)
    {
        var driver = new TopologyTestDriver(app => app.MapStream<string, int>("numbers")
            .WithTopologyName("sum")
            .Window(_size, grace: _grace)
            .Aggregate(seed: () => 0, update: (sum, value) => sum + value)
            .Into((_, window, sum) =>
            {
                results.Add((window.Start.ToUnixTimeMilliseconds(), window.End.ToUnixTimeMilliseconds(), sum));
                return Task.CompletedTask;
            }));
        driver.Assign(new TopicPartition("numbers", 0));
        return driver;
    }

    private static async Task<int> CountStateAsync(TopologyTestDriver driver, int partition)
    {
        var count = 0;
        var store = driver.GetStore(StreamWindowing.StateStoreName, new StreamTaskId(driver.TopologyId, partition));
        await foreach (var _ in store.GetItems())
        {
            count++;
        }
        return count;
    }
}