using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using System.Text;

namespace MinimalKafka.Tests;

public class StreamProcessingTests
{
    [Fact]
    public void AddMinimalKafka_ShouldRegisterInMemoryStreamStoreFactory()
    {
        var services = new ServiceCollection();

        services.AddMinimalKafka();

        using var provider = services.BuildServiceProvider();
        var storeFactory = provider.GetRequiredService<IKafkaStoreFactory>();

        storeFactory.Should().BeOfType<InMemoryKafkaStoreFactory>();
    }

    [Fact]
    public void MapStream_Into_ShouldCompileTypedSourceAndProcessorNodes()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);

        app.MapStream<Guid, OrderCreated>("orders")
            .Into((_, _, _) => Task.CompletedTask);

        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Should().ContainSingle().Subject;
        topology.Sources.Should().ContainSingle();
        topology.Sources[0].Topic.Should().Be("orders");
        topology.Sources[0].KeyType.Should().Be<Guid>();
        topology.Sources[0].ValueType.Should().Be<OrderCreated>();
        topology.Operator.Kind.Should().Be(StreamOperatorKind.Process);
        topology.Operator.InputSourceIds.Should().ContainSingle().Which.Should().Be(topology.Sources[0].Id);
        topology.Operator.Handlers.Should().ContainSingle();
    }

    [Fact]
    public void StreamTopologyCompiler_ShouldAssignStableTopologyAndLocalNodeIds()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);

        app.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);
        app.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);

        var topologies = provider.GetRequiredService<StreamTopologyRegistry>().Topologies;
        topologies.Select(topology => topology.Id).Distinct().Should().ContainSingle();
        topologies.Select(topology => topology.Sources.Single().Id).Should().OnlyContain(id => id == "source-0");
        topologies.Select(topology => topology.Operator.Id).Should().OnlyContain(id => id == "operator-0");

        var restartedProvider = BuildServiceProvider(out _);
        IApplicationBuilder restartedApp = new ApplicationBuilder(restartedProvider);
        restartedApp.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);
        restartedProvider.GetRequiredService<StreamTopologyRegistry>().Topologies.Single().Id
            .Should().Be(topologies[0].Id);
    }

    [Fact]
    public async Task NamedTopologies_IsolateSameShapedStreamsAndRemainStableAcrossRegistrationOrder()
    {
        using var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        byte[]? secondObserved = null;
        var firstCalls = 0;
        var secondCalls = 0;
        app.MapStream<Guid, OrderCreated>("orders").WithTopologyName("first")
            .Into(async (context, _, _) =>
            {
                firstCalls++;
                _ = await context.GetTopicStore("custom").AddOrUpdate("key"u8, "first"u8);
            });
        app.MapStream<Guid, OrderCreated>("orders").WithTopologyName("second")
            .Into(async (context, _, _) =>
            {
                secondCalls++;
                secondObserved = await context.GetTopicStore("custom").FindByKeyAsync("key"u8);
            });

        var topologies = provider.GetRequiredService<StreamTopologyRegistry>().Topologies;
        Assert.NotEqual(topologies[0].Id, topologies[1].Id);
        await ProcessAsync(await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample));
        Assert.Equal(1, firstCalls);
        Assert.Equal(1, secondCalls);
        Assert.Null(secondObserved);

        using var restartedProvider = BuildServiceProvider(out _);
        IApplicationBuilder restartedApp = new ApplicationBuilder(restartedProvider);
        restartedApp.MapStream<Guid, OrderCreated>("orders").WithTopologyName("second")
            .Into((_, _, _) => Task.CompletedTask);
        restartedApp.MapStream<Guid, OrderCreated>("orders").WithTopologyName("first")
            .Into((_, _, _) => Task.CompletedTask);
        var restarted = restartedProvider.GetRequiredService<StreamTopologyRegistry>().Topologies;
        Assert.Equal(topologies[0].Id, restarted[1].Id);
        Assert.Equal(topologies[1].Id, restarted[0].Id);
    }

    [Fact]
    public void NamedTopologies_RejectDuplicateAndInvalidNamesWithoutRegisteringSources()
    {
        using var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var builder = app.MapStream<Guid, OrderCreated>("orders");
        Assert.Throws<ArgumentNullException>(() => builder.WithTopologyName(null!));
        Assert.Throws<ArgumentException>(() => builder.WithTopologyName(" "));
        Assert.Throws<EncoderFallbackException>(() =>
            builder.WithTopologyName("\uD800").Into((_, _, _) => Task.CompletedTask));
        builder.WithTopologyName("unique").Into((_, _, _) => Task.CompletedTask);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            app.MapStream<Guid, OrderCreated>("other").WithTopologyName("unique")
                .Into((_, _, _) => Task.CompletedTask));

        Assert.Contains("unique", exception.Message);
        Assert.Single(provider.GetRequiredService<StreamTopologyRegistry>().Topologies);
        Assert.Equal(["orders"], provider.GetRequiredService<TopicRegistry>().GetTopics());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedTopologies_PropagateNameToJoin(bool predicate)
    {
        using var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var join = app.MapStream<Guid, OrderCreated>("orders").WithTopologyName("join")
            .Join<Guid, PaymentReceived>("payments");
        if (predicate)
        {
            join.On((_, _) => true).Into((_, _) => Task.CompletedTask);
        }
        else
        {
            join.OnKey().Into((_, _) => Task.CompletedTask);
        }

        Assert.Equal("join", provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Single().Name);
    }

    [Fact]
    public void StreamTopologyCompiler_ShouldRejectOperatorsWithUnknownSources()
    {
        var provider = BuildServiceProvider(out _);
        var compiler = provider.GetRequiredService<StreamTopologyCompiler>();
        var topicRegistry = provider.GetRequiredService<TopicRegistry>();
        var source = new StreamSourceNode("source", "orders", typeof(Guid), typeof(OrderCreated));
        var topology = new StreamTopologyDefinition(
            "topology",
            [source],
            new StreamOperatorNode(
                "processor",
                StreamOperatorKind.Process,
                ["missing-source"],
                [new StreamHandlerBinding("source", _ => Task.CompletedTask)],
                []));

        var exception = Assert.Throws<InvalidOperationException>(() => compiler.Register(topology));

        Assert.Contains("invalid or duplicate source", exception.Message);
        Assert.Empty(topicRegistry.GetTopics());
        Assert.Empty(provider.GetRequiredService<StreamTopologyRegistry>().Topologies);
    }

    [Fact]
    public void MapStream_ToTable_ShouldCompileTableSinkNode()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);

        app.MapStream<Guid, OrderCreated>("orders").ToTable("order-table");

        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Should().ContainSingle().Subject;
        topology.Operator.Kind.Should().Be(StreamOperatorKind.Table);
        topology.Operator.OutputTopics.Should().ContainSingle().Which.Should().Be("order-table");
    }

    [Fact]
    public async Task StreamSources_AreSubscribedWithoutRegisteringStreamCallbacks()
    {
        using var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var calls = 0;
        app.MapStream<Guid, OrderCreated>("orders")
            .Join<Guid, PaymentReceived>("payments").OnKey()
            .Into((_, _, _) => { calls++; return Task.CompletedTask; });

        var registry = provider.GetRequiredService<TopicRegistry>();
        Assert.Equal(["orders", "payments"], registry.GetTopics().OrderBy(x => x).ToArray());
        var registration = registry.Topics["orders"];
        Assert.True(registration.UsesKafkaTransactions);
        Assert.Null(registration.NonStreamHandler);
        var context = await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample);
        await registration.Handler(context);
        Assert.Equal(0, calls);
        await ProcessAsync(context);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamAndOrdinaryHandlers_PreserveConfigurationAndRunSeparately(bool streamFirst)
    {
        using var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var ordinaryCalls = 0;
        var streamCalls = 0;
        void MapStream() => app.MapStream<Guid, OrderCreated>("orders")
            .Into((_, _, _) => { streamCalls++; return Task.CompletedTask; });
        void MapOrdinary() => app.MapTopic("orders", (Func<KafkaContext, Task>)(_ =>
            {
                ordinaryCalls++;
                return Task.CompletedTask;
            }))
            .UseFormat("configured-format")
            .Use((context, next) => next(context));

        if (streamFirst) { MapStream(); MapOrdinary(); }
        else { MapOrdinary(); MapStream(); }
        MapStream();

        var registry = provider.GetRequiredService<TopicRegistry>();
        Assert.Equal(["orders"], registry.GetTopics());
        var registration = registry.Topics["orders"];
        Assert.Equal("configured-format", registration.Format);
        Assert.Single(registration.Middleware);
        Assert.True(registration.UsesKafkaTransactions);
        Assert.NotNull(registration.NonStreamHandler);
        var context = await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample);
        await registration.Handler(context);
        Assert.Equal(1, ordinaryCalls);
        Assert.Equal(0, streamCalls);
        await ProcessAsync(context);
        Assert.Equal(1, ordinaryCalls);
        Assert.Equal(2, streamCalls);
    }

    [Fact]
    public async Task MapStream_Into_ShouldPersistStateAndInvokeProcessor()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        OrderCreated? stored = null;

        app.MapStream<Guid, OrderCreated>("orders")
            .Into(async (context, key, value) =>
            {
                key.Should().Be(value.Id);
                stored = await context.GetTopicStore("orders").FindByKeyAsync<Guid, OrderCreated>(key);
            });

        await ProcessAsync(await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample));

        stored.Should().Be(OrderCreated.Sample);
    }

    [Fact]
    public async Task MapStream_Into_ShouldUseTaskScopedStoreWhenTaskIdIsSet()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);
        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Single();
        var taskId = new StreamTaskId(topology.Id, 0);
        var context = await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample);
        await ProcessAsync(context);

        var storeFactory = provider.GetRequiredService<IKafkaStoreFactory>();
        var key = await SerializeAsync(provider, "orders", OrderCreated.Sample.Id, new KafkaHeaders());
        Assert.NotNull(await storeFactory.GetStore("orders", taskId).FindByKeyAsync(key));
        Assert.Null(await storeFactory.GetStore("orders", new StreamTaskId(topology.Id, 1)).FindByKeyAsync(key));
    }

    [Fact]
    public async Task StreamStateWithoutTask_ThrowsInsteadOfUsingSharedState()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);
        var context = await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample);
        context.StreamTaskId = null;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => StreamSourceBuilder<Guid, OrderCreated>.StoreCurrentMessageAsync(context));
        Assert.Contains("requires a stream task", error.Message);
        Assert.Contains("requires a stream task",
            Assert.Throws<InvalidOperationException>(() => new StreamContext(context).GetTopicStore("orders")).Message);
    }

    [Fact]
    public async Task MapStream_Join_OnKey_ShouldInvokeProcessorFromBothSides()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var results = new List<(Guid Key, OrderCreated? Order, PaymentReceived? Payment, string Topic)>();

        app.MapStream<Guid, OrderCreated>("orders")
            .Join<Guid, PaymentReceived>("payments")
            .OnKey()
            .Into((context, key, value) =>
            {
                results.Add((key, value.Item1, value.Item2, context.TopicName));
                return Task.CompletedTask;
            });

        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Should().ContainSingle().Subject;
        topology.Sources.Select(source => source.Topic).Should().BeEquivalentTo(["orders", "payments"]);
        topology.Operator.Kind.Should().Be(StreamOperatorKind.KeyJoin);
        topology.Operator.Handlers.Should().HaveCount(2);

        await ProcessAsync(await CreateContextAsync(provider, "orders", OrderCreated.Sample.Id, OrderCreated.Sample));
        await ProcessAsync(await CreateContextAsync(provider, "payments", PaymentReceived.Sample.OrderId, PaymentReceived.Sample));

        results.Should().HaveCount(2);
        results[0].Topic.Should().Be("orders");
        results[0].Order.Should().Be(OrderCreated.Sample);
        results[0].Payment.Should().BeNull();
        results[1].Topic.Should().Be("payments");
        results[1].Key.Should().Be(OrderCreated.Sample.Id);
        results[1].Order.Should().Be(OrderCreated.Sample);
        results[1].Payment.Should().Be(PaymentReceived.Sample);
    }

    [Fact]
    public async Task MapStream_Join_OnPredicate_ShouldInvokeProcessorFromRightSide()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var results = new List<(Guid Key, ValueJoinedOrder? Order, ValueJoinedPayment? Payment, string Topic)>();

        app.MapStream<Guid, ValueJoinedOrder>("orders")
            .InnerJoin<Guid, ValueJoinedPayment>("payments")
            .On((order, payment) => order.CustomerCode == payment.CustomerCode)
            .Into((context, key, value) =>
            {
                results.Add((key, value.Item1, value.Item2, context.TopicName));
                return Task.CompletedTask;
            });

        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Should().ContainSingle().Subject;
        topology.Operator.Kind.Should().Be(StreamOperatorKind.PredicateJoin);
        topology.Operator.Handlers.Should().HaveCount(2);

        var order = new ValueJoinedOrder(Guid.Parse("44444444-4444-4444-4444-444444444444"), "customer-a");
        var payment = new ValueJoinedPayment(Guid.Parse("55555555-5555-5555-5555-555555555555"), "customer-a", 25m);

        await ProcessAsync(await CreateContextAsync(provider, "orders", order.Id, order));
        await ProcessAsync(await CreateContextAsync(provider, "payments", payment.Id, payment));

        results.Should().HaveCount(1);
        results[0].Topic.Should().Be("payments");
        results[0].Key.Should().Be(payment.Id);
        results[0].Order.Should().Be(order);
        results[0].Payment.Should().Be(payment);
    }

    [Fact]
    public async Task MapStream_Join_OnPredicate_ShouldInvokeProcessorForEachStoredMatch()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var results = new List<(Guid Key, ValueJoinedOrder? Order, ValueJoinedPayment? Payment, string Topic)>();

        app.MapStream<Guid, ValueJoinedOrder>("orders")
            .InnerJoin<Guid, ValueJoinedPayment>("payments")
            .On((order, payment) => order.CustomerCode == payment.CustomerCode)
            .Into((context, key, value) =>
            {
                results.Add((key, value.Item1, value.Item2, context.TopicName));
                return Task.CompletedTask;
            });

        var payment1 = new ValueJoinedPayment(Guid.Parse("66666666-6666-6666-6666-666666666666"), "customer-b", 10m);
        var payment2 = new ValueJoinedPayment(Guid.Parse("77777777-7777-7777-7777-777777777777"), "customer-b", 20m);
        var order = new ValueJoinedOrder(Guid.Parse("88888888-8888-8888-8888-888888888888"), "customer-b");

        await ProcessAsync(await CreateContextAsync(provider, "payments", payment1.Id, payment1));
        await ProcessAsync(await CreateContextAsync(provider, "payments", payment2.Id, payment2));
        await ProcessAsync(await CreateContextAsync(provider, "orders", order.Id, order));

        results.Should().HaveCount(2);
        results.Should().OnlyContain(result => result.Topic == "orders" && result.Key == order.Id && result.Order == order);
        results.Select(result => result.Payment).Should().BeEquivalentTo([payment1, payment2]);
    }

    [Fact]
    public async Task MapStream_Join_OnPredicate_WithoutKeyParameter_ShouldSupportDifferentCurrentKeyTypes()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var results = new List<(string Topic, JoinLocation? Location, JoinPlayerPosition? Position)>();

        app.MapStream<int, JoinLocation>("locations")
            .InnerJoin<Guid, JoinPlayerPosition>("positions")
            .On((location, position) => location.Id == position.LocationId)
            .Into((context, value) =>
            {
                results.Add((context.TopicName, value.Item1, value.Item2));
                return Task.CompletedTask;
            });

        var location = new JoinLocation(7, "seven");
        var position = new JoinPlayerPosition(Guid.Parse("99999999-9999-9999-9999-999999999999"), 7);

        await ProcessAsync(await CreateContextAsync(provider, "locations", location.Id, location));
        await ProcessAsync(await CreateContextAsync(provider, "positions", position.PlayerId, position));

        results.Should().HaveCount(1);
        results[0].Topic.Should().Be("positions");
        results[0].Location.Should().Be(location);
        results[0].Position.Should().Be(position);
    }

    [Fact]
    public void MapStream_Join_OnPredicate_WithKeyParameter_ShouldThrow_WhenKeyTypesDiffer()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            app.MapStream<int, JoinLocation>("locations")
                .InnerJoin<Guid, JoinPlayerPosition>("positions")
                .On((location, position) => location.Id == position.LocationId)
                .Into((context, key, value) => Task.CompletedTask));

        exception.Message.Should().Contain("requires both topics to use the same key type");
    }

    [Fact]
    public async Task MapStream_Join_OnPredicate_ShouldYieldUnmatchedResultForLeftJoin()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var results = new List<(Guid Key, ValueJoinedOrder? Order, ValueJoinedPayment? Payment, string Topic)>();

        app.MapStream<Guid, ValueJoinedOrder>("orders")
            .Join<Guid, ValueJoinedPayment>("payments")
            .On((order, payment) => order.CustomerCode == payment.CustomerCode)
            .Into((context, key, value) =>
            {
                results.Add((key, value.Item1, value.Item2, context.TopicName));
                return Task.CompletedTask;
            });

        var unmatchedPayment = new ValueJoinedPayment(Guid.Parse("99999999-9999-9999-9999-999999999999"), "customer-x", 15m);
        var unmatchedOrder = new ValueJoinedOrder(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "customer-y");

        await ProcessAsync(await CreateContextAsync(provider, "payments", unmatchedPayment.Id, unmatchedPayment));
        results.Clear();

        await ProcessAsync(await CreateContextAsync(provider, "orders", unmatchedOrder.Id, unmatchedOrder));

        results.Should().HaveCount(1);
        results[0].Topic.Should().Be("orders");
        results[0].Key.Should().Be(unmatchedOrder.Id);
        results[0].Order.Should().Be(unmatchedOrder);
        results[0].Payment.Should().BeNull();
    }

    [Fact]
    public async Task MapStream_Branch_ShouldRouteMatchingBranchOrDefault()
    {
        var provider = BuildServiceProvider(out var producer);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapStream<Guid, RoutedOrder>("orders")
            .Branch(branches =>
            {
                branches.Branch((_, value) => value.Type == "priority").To("priority-orders");
                branches.DefaultBranch("standard-orders");
            });

        var topology = provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Should().ContainSingle().Subject;
        topology.Operator.Kind.Should().Be(StreamOperatorKind.Branch);
        topology.Operator.OutputTopics.Should().BeEquivalentTo(["priority-orders", "standard-orders"]);

        await ProcessAsync(await CreateContextAsync(provider, "orders", RoutedOrder.Priority.Id, RoutedOrder.Priority));
        await ProcessAsync(await CreateContextAsync(provider, "orders", RoutedOrder.Standard.Id, RoutedOrder.Standard));

        producer.Messages.Should().HaveCount(2);
        producer.Messages[0].Topic.Should().Be("priority-orders");
        producer.Messages[0].Key.Should().Be(RoutedOrder.Priority.Id);
        producer.Messages[0].Value.Should().Be(RoutedOrder.Priority);
        producer.Messages[1].Topic.Should().Be("standard-orders");
        producer.Messages[1].Key.Should().Be(RoutedOrder.Standard.Id);
        producer.Messages[1].Value.Should().Be(RoutedOrder.Standard);
    }

    [Fact]
    public async Task MapStream_Branch_ShouldRouteOnlyToFirstMatchingBranch()
    {
        var provider = BuildServiceProvider(out var producer);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapStream<Guid, RoutedOrder>("orders")
            .Branch(branches =>
            {
                branches.Branch((_, _) => true).To("first");
                branches.Branch((_, _) => true).To("second");
                branches.DefaultBranch("default");
            });

        await ProcessAsync(await CreateContextAsync(provider, "orders", RoutedOrder.Priority.Id, RoutedOrder.Priority));

        producer.Messages.Should().ContainSingle();
        producer.Messages[0].Topic.Should().Be("first");
    }

    [Fact]
    public async Task MapStream_Into_ShouldDeleteStoredValueAndSkipProcessorForTombstone()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        var processorCalls = 0;
        app.MapStream<Guid, OrderCreated>("orders")
            .Into((_, _, _) =>
            {
                processorCalls++;
                return Task.CompletedTask;
            });

        var key = OrderCreated.Sample.Id;
        await ProcessAsync(await CreateContextAsync(provider, "orders", key, OrderCreated.Sample));
        await ProcessAsync(await CreateTombstoneContextAsync(provider, "orders", key));

        var keyBytes = await SerializeAsync(provider, "orders", key, new KafkaHeaders());
        var taskId = new StreamTaskId(provider.GetRequiredService<StreamTopologyRegistry>().Topologies.Single().Id, 0);
        var store = provider.GetRequiredService<IKafkaStoreFactory>().GetStore("orders", taskId);
        Assert.Null(await store.FindByKeyAsync(keyBytes));
        Assert.Equal(1, processorCalls);
    }

    [Fact]
    public async Task MapStream_Into_ShouldThrowForNullKey()
    {
        var provider = BuildServiceProvider(out _);
        IApplicationBuilder app = new ApplicationBuilder(provider);
        app.MapStream<Guid, OrderCreated>("orders").Into((_, _, _) => Task.CompletedTask);
        var value = await SerializeAsync(provider, "orders", OrderCreated.Sample, new KafkaHeaders());
        var context = new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Message = new Message<byte[], byte[]>
                {
                    Key = null!,
                    Value = value,
                    Headers = []
                }
            },
            provider.GetRequiredService<IKafkaProducer>(),
            provider,
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessAsync(context));
        Assert.Contains("has no key", exception.Message);
    }

    private static ServiceProvider BuildServiceProvider(out TestKafkaProducer producer)
    {
        var services = new ServiceCollection();
        producer = new TestKafkaProducer();
        services.AddSingleton<IKafkaProducer>(producer);
        services.AddMinimalKafka();
        return services.BuildServiceProvider();
    }

    private static async Task ProcessAsync(KafkaContext context)
    {
        var registry = context.RequestServices.GetRequiredService<StreamTopologyRegistry>();
        var manager = new StreamTaskManager(registry);
        var partition = new Partition(context.Partition);
        manager.Assign(registry.Topologies.SelectMany(topology => topology.Sources)
            .Select(source => new TopicPartition(source.Topic, partition)).Distinct());
        var result = new ConsumeResult<byte[], byte[]> { Topic = context.Topic, Partition = partition };
        try
        {
            await manager.ProcessAsync(result, context);
        }
        finally
        {
            manager.CloseAll();
        }
    }

    private static async Task<KafkaContext> CreateContextAsync<TKey, TValue>(
        IServiceProvider provider,
        string topic,
        TKey key,
        TValue value)
    {
        var headers = new KafkaHeaders();
        var keyBytes = await SerializeAsync(provider, topic, key, headers);
        var valueBytes = await SerializeAsync(provider, topic, value, headers);

        return new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = topic,
                Message = new Message<byte[], byte[]>
                {
                    Key = keyBytes,
                    Value = valueBytes,
                    Headers = headers.AsConfluentHeaders()
                }
            },
            provider.GetRequiredService<IKafkaProducer>(),
            provider,
            CancellationToken.None);
    }

    private static async Task<KafkaContext> CreateTombstoneContextAsync<TKey>(
        IServiceProvider provider,
        string topic,
        TKey key)
    {
        var headers = new KafkaHeaders();
        var keyBytes = await SerializeAsync(provider, topic, key, headers);
        return new KafkaContext(
            new ConsumeResult<byte[], byte[]>
            {
                Topic = topic,
                Message = new Message<byte[], byte[]>
                {
                    Key = keyBytes,
                    Value = null!,
                    Headers = headers.AsConfluentHeaders()
                }
            },
            provider.GetRequiredService<IKafkaProducer>(),
            provider,
            CancellationToken.None);
    }

    private static Task<byte[]> SerializeAsync<T>(IServiceProvider provider, string topic, T value, KafkaHeaders headers)
    {
        return value switch
        {
            byte[] bytes => Task.FromResult(bytes),
            string text => Task.FromResult(Encoding.UTF8.GetBytes(text)),
            _ => provider.GetRequiredService<IKafkaSerializerRegistry>()
                .Get(null)
                .SerializeAsync(value!, topic, headers, CancellationToken.None)
        };
    }

    private sealed class TestKafkaProducer : IKafkaProducer
    {
        public List<ProducedMessage> Messages { get; } = [];

        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic,
            TKey key,
            TValue value,
            KafkaHeaders? headers = null,
            string? format = null,
            CancellationToken cancellationToken = default)
        {
            Messages.Add(new ProducedMessage(topic, key, value, format));
            return Task.FromResult(new DeliveryResult<byte[], byte[]>
            {
                Topic = topic,
                Message = new Message<byte[], byte[]>
                {
                    Headers = (headers ?? new KafkaHeaders()).AsConfluentHeaders()
                }
            });
        }
    }

    private sealed record ProducedMessage(string Topic, object? Key, object? Value, string? Format);

    private sealed record OrderCreated(Guid Id, string Description)
    {
        public static readonly OrderCreated Sample = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "created");
    }

    private sealed record PaymentReceived(Guid OrderId, decimal Amount)
    {
        public static readonly PaymentReceived Sample = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), 19.95m);
    }

    private sealed record ValueJoinedOrder(Guid Id, string CustomerCode);

    private sealed record ValueJoinedPayment(Guid Id, string CustomerCode, decimal Amount);

    private sealed record JoinLocation(int Id, string Name);

    private sealed record JoinPlayerPosition(Guid PlayerId, int LocationId);

    private sealed record RoutedOrder(Guid Id, string Type)
    {
        public static readonly RoutedOrder Priority = new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "priority");
        public static readonly RoutedOrder Standard = new(Guid.Parse("33333333-3333-3333-3333-333333333333"), "standard");
    }
}
