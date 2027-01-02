using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MinimalKafka.Attributes;
using MinimalKafka.Hosting;
using MinimalKafka.Middleware;
using MinimalKafka.Middleware.Resilience;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Serialization;
using MinimalKafka.Stream;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace MinimalKafka.Tests.Hosting;

public class CatchAll : IConsumerMiddleware
{
    public async Task InvokeAsync(KafkaContext context, ConsumerDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (Exception)
        {
        }
    }

    public class KafkaConsumerBackgroundServiceTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ExecuteAsync_WhenJoinSideIsUnassigned_DefersUntilItArrives(bool release, bool lost)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var calls = 0;
            ConsumerDelegate handler = _ =>
            {
                calls++;
                return Task.CompletedTask;
            };
            var topologyRegistry = new StreamTopologyRegistry();
            topologyRegistry.Add(new StreamTopologyDefinition(
                "join-topology",
                [
                    new StreamSourceNode("left", "orders", typeof(string), typeof(string)),
                    new StreamSourceNode("right", "payments", typeof(string), typeof(string))
                ],
                new StreamOperatorNode(
                    "join",
                    StreamOperatorKind.KeyJoin,
                    ["left", "right"],
                    [new StreamHandlerBinding("left", handler), new StreamHandlerBinding("right", handler)],
                    [])));
            var result = new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(0),
                Offset = new Offset(7),
                Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = "value"u8.ToArray(), Headers = [] }
            };
            var consumer = new StubKafkaConsumer(null, result);
            var factory = new StubKafkaConsumerFactory(consumer, new TopicPartition("orders", new Partition(0)));
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), cts.Cancel);
            consumer.OnDefer = offset =>
            {
                Assert.Equal(result.TopicPartitionOffset, offset);
                Assert.Equal(0, calls);
                Assert.Equal(0, transaction.BeginCallCount);
                Assert.Empty(consumer.Resumed);
                consumer.Enqueue(null);
                consumer.Enqueue(result);
                consumer.OnNextConsume = () =>
                {
                    if (release)
                    {
                        consumer.ReleasePartitions(lost, result.TopicPartitionOffset);
                        consumer.AssignPartitions(result.TopicPartition);
                    }

                    consumer.AssignPartitions(new TopicPartition("payments", new Partition(0)));
                };
            };
            var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                new TopicRegistry(),
                factory,
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                topologyRegistry,
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Contains(result.TopicPartition, consumer.Resumed);
            Assert.Equal(1, calls);
            Assert.Equal(1, transaction.CommitCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_AssignedStreamTaskRunsOnceAlongsideOrdinaryHandler()
        {
            using var cts = new CancellationTokenSource();
            var ordinaryCalls = 0;
            var streamCalls = 0;
            var registry = new TopicRegistry();
            ConsumerDelegate streamHandler = context =>
            {
                Assert.Equal(new StreamTaskId("orders-topology", 0), context.StreamTaskId);
                streamCalls++;
                return Task.CompletedTask;
            };
            registry.Add("orders", streamHandler, useKafkaTransactions: true);
            registry.Add("orders", (Func<KafkaContext, Task>)(_ =>
            {
                ordinaryCalls++;
                return Task.CompletedTask;
            }));
            var topologyRegistry = new StreamTopologyRegistry();
            topologyRegistry.Add(new StreamTopologyDefinition(
                "orders-topology",
                [new StreamSourceNode("source", "orders", typeof(string), typeof(string))],
                new StreamOperatorNode(
                    "processor",
                    StreamOperatorKind.Process,
                    ["source"],
                    [new StreamHandlerBinding("source", streamHandler)],
                    [])));

            var consumer = new StubKafkaConsumer(null, new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(0),
                Offset = new Offset(1),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = []
                }
            });
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), cts.Cancel);
            var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer, new TopicPartition("orders", new Partition(0))),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                topologyRegistry,
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(1, ordinaryCalls);
            Assert.Equal(1, streamCalls);
            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal(1, transaction.CommitCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_WhenMessageValueIsInvalidJson_AndCatchAllHandlesIt_ShouldCommit()
        {
            var registry = new TopicRegistry();
            var handlerInvoked = false;

            Task Handle([FromValue] OrderPayload _)
            {
                handlerInvoked = true;
                return Task.CompletedTask;
            }

            var reg = registry.Add("orders", (Func<OrderPayload, Task>)Handle);

            reg.Middleware.Add((_) => new CatchAll());

            using var cts = new CancellationTokenSource();
            var consumer = new StubKafkaConsumer(
                () => cts.Cancel(),
                new ConsumeResult<byte[], byte[]>
                {
                    Topic = "orders",
                    Partition = new Partition(3),
                    Offset = new Offset(9),
                    Message = new Message<byte[], byte[]>
                    {
                        Key = Encoding.UTF8.GetBytes("customer-1"),
                        Value = Encoding.UTF8.GetBytes("{ invalid json"),
                        Headers = []
                    }
                });

            var services = new ServiceCollection();
            services.AddOptions<SerializationOptions>();
            services.AddSingleton<IKafkaSerializer, JsonMessageSerializer>();
            services.AddSingleton<IKafkaSerializerRegistry, MessageSerializerRegistry>();
            await using var provider = services.BuildServiceProvider();

            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);

            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                provider.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(new UnusedKafkaTransaction()),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.False(handlerInvoked);
            Assert.Equal(1, consumer.CommitCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_WhenStreamRegistrationRuns_ShouldCommitThroughKafkaTransaction()
        {
            var registry = new TopicRegistry();
            using var cts = new CancellationTokenSource();
            var transactionalProducer = Substitute.For<IKafkaProducer>();
            var transaction = new StubKafkaTransaction(transactionalProducer, cts.Cancel);
            var transactionFactory = new StubKafkaTransactionFactory(transaction);
            var producer = Substitute.For<IKafkaProducer>();
            var result = new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(2),
                Offset = new Offset(4),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = []
                }
            };
            registry.Add(
                "orders",
                (Func<KafkaContext, Task>)(context =>
                {
                    Assert.Same(transactionalProducer, context.Producer);
                    return Task.CompletedTask;
                }),
                useKafkaTransactions: true);

            var consumer = new StubKafkaConsumer(null, result);
            var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                producer,
                transactionFactory,
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal(1, transaction.CommitCallCount);
            Assert.Equal(0, transaction.AbortCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_CachesTransactionByInputPartition()
        {
            using var cts = new CancellationTokenSource();
            var registry = new TopicRegistry();
            registry.Add("orders", (Func<KafkaContext, Task>)(_ => Task.CompletedTask), useKafkaTransactions: true);
            var firstPartition = new TopicPartition("orders", new Partition(1));
            var secondPartition = new TopicPartition("orders", new Partition(2));
            var results = new[]
            {
                CreateResult(firstPartition, 1),
                CreateResult(secondPartition, 1),
                CreateResult(firstPartition, 2)
            };
            var consumer = new StubKafkaConsumer(null, results);
            var transactions = new Dictionary<TopicPartition, StubKafkaTransaction>();
            var commitCount = 0;
            var transactionFactory = new StubKafkaTransactionFactory(partition =>
            {
                var transaction = new StubKafkaTransaction(
                    Substitute.For<IKafkaProducer>(),
                    () =>
                    {
                        if (++commitCount == results.Length)
                        {
                            cts.Cancel();
                        }
                    });
                transactions.Add(partition, transaction);
                return transaction;
            });
            using var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                transactionFactory,
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(new[] { firstPartition, secondPartition }, transactionFactory.CreatedFor);
            Assert.Equal(2, transactions[firstPartition].BeginCallCount);
            Assert.Equal(2, transactions[firstPartition].CommitCallCount);
            Assert.Equal(1, transactions[secondPartition].BeginCallCount);
            Assert.Equal(1, transactions[secondPartition].CommitCallCount);
            Assert.All(transactions.Values, transaction => Assert.Equal(1, transaction.DisposeCallCount));
        }

        [Fact]
        public async Task ExecuteAsync_DisposesAndRecreatesTransactionAfterPartitionRelease()
        {
            using var cts = new CancellationTokenSource();
            var registry = new TopicRegistry();
            registry.Add("orders", (Func<KafkaContext, Task>)(_ => Task.CompletedTask), useKafkaTransactions: true);
            var partition = new TopicPartition("orders", new Partition(1));
            var consumer = new StubKafkaConsumer(null, CreateResult(partition, 1), CreateResult(partition, 2));
            var created = new List<StubKafkaTransaction>();
            var commits = 0;
            var transactionFactory = new StubKafkaTransactionFactory(topicPartition =>
            {
                var transaction = new StubKafkaTransaction(
                    Substitute.For<IKafkaProducer>(),
                    () =>
                    {
                        if (++commits == 1)
                        {
                            consumer.OnNextConsume = () =>
                            {
                                consumer.ReleasePartitions(
                                    false,
                                    new TopicPartitionOffset(partition, new Offset(1)));
                                consumer.AssignPartitions(partition);
                            };
                        }
                        else
                        {
                            cts.Cancel();
                        }
                    });
                created.Add(transaction);
                return transaction;
            });
            using var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                transactionFactory,
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(new[] { partition, partition }, transactionFactory.CreatedFor);
            Assert.Equal(2, created.Count);
            Assert.All(created, transaction => Assert.Equal(1, transaction.DisposeCallCount));
        }

        [Fact]
        public async Task ExecuteAsync_WhenStreamHandlerFails_ShouldAbortTransactionWithoutCommittingOffset()
        {
            var registry = new TopicRegistry();
            using var cts = new CancellationTokenSource();
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), () => { });
            registry.Add(
                "orders",
                (Func<KafkaContext, Task>)(_ => throw new InvalidOperationException("handler failed")),
                useKafkaTransactions: true);

            var consumer = new StubKafkaConsumer(null, new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(1),
                Offset = new Offset(3),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = []
                }
            });
            var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            var exception = await Assert.ThrowsAsync<TargetInvocationException>(
                () => InvokeExecuteAsync(service, cts.Token));

            Assert.Equal("handler failed", exception.InnerException!.Message);
            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal(0, transaction.CommitCallCount);
            Assert.Equal(1, transaction.AbortCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        public async Task ExecuteAsync_WhenConsumerCleanupFails_DisposesResourcesAndPreservesProcessingFailure(
            bool processingFails, bool closeFails)
        {
            using var cts = new CancellationTokenSource();
            var registry = new TopicRegistry();
            registry.Add(
                "orders",
                (Func<KafkaContext, Task>)(_ => processingFails
                    ? throw new InvalidOperationException("processing failed")
                    : Task.CompletedTask),
                useKafkaTransactions: true);
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), cts.Cancel);
            var consumer = new StubKafkaConsumer(null, new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(0),
                Offset = new Offset(1),
                Message = new Message<byte[], byte[]> { Key = "key"u8.ToArray(), Value = "value"u8.ToArray(), Headers = [] }
            })
            {
                OnClose = closeFails ? () => throw new InvalidOperationException("close failed") : null,
                OnDispose = !closeFails ? () => throw new InvalidOperationException("dispose failed") : null
            };
            using var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            var exception = await Record.ExceptionAsync(() => InvokeExecuteAsync(service, cts.Token));

            if (processingFails)
            {
                Assert.Equal("processing failed", Assert.IsType<TargetInvocationException>(exception).InnerException!.Message);
                Assert.Equal(1, transaction.AbortCallCount);
            }
            else
            {
                Assert.Equal(closeFails ? "close failed" : "dispose failed", Assert.IsType<InvalidOperationException>(exception).Message);
            }

            Assert.Equal(1, consumer.CloseCallCount);
            Assert.Equal(1, consumer.DisposeCallCount);
            Assert.Equal(1, transaction.DisposeCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_WhenStoppingConsumerCloseFails_DoesNotCloseItTwice()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var registry = new TopicRegistry();
            registry.Add("orders", (Func<KafkaContext, Task>)(_ => Task.CompletedTask), useKafkaTransactions: true);
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), () => { });
            var running = true;
            var consumer = new StubKafkaConsumer(null)
            {
                OnNextConsume = () => running = false,
                OnClose = () => throw new InvalidOperationException("close failed")
            };
            using var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(_ => running);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => InvokeExecuteAsync(service, cts.Token));

            Assert.Equal("close failed", exception.Message);
            Assert.Equal(1, consumer.CloseCallCount);
            Assert.Equal(1, consumer.DisposeCallCount);
            Assert.Equal(0, transaction.DisposeCallCount);
        }

        [Fact]
        public async Task ExecuteAsync_WhenStreamRetrySucceeds_ShouldAbortFailedAttemptBeforeCommitting()
        {
            var registry = new TopicRegistry();
            using var cts = new CancellationTokenSource();
            var transaction = new StubKafkaTransaction(Substitute.For<IKafkaProducer>(), cts.Cancel);
            var attempts = 0;
            var registration = registry.Add(
                "orders",
                (Func<KafkaContext, Task>)(_ =>
                {
                    if (++attempts == 1)
                    {
                        throw new InvalidOperationException("retry me");
                    }

                    return Task.CompletedTask;
                }),
                useKafkaTransactions: true);
            registration.Middleware.Add(_ => new RetryMiddleware(
                new RetryOptions { MaxAttempts = 2, Delay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero },
                NullLogger<RetryMiddleware>.Instance));

            var consumer = new StubKafkaConsumer(null, new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(1),
                Offset = new Offset(3),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = []
                }
            });
            var services = new ServiceCollection().BuildServiceProvider();
            var runtimeControl = Substitute.For<IConsumerRuntimeControl>();
            runtimeControl.IsRunning.Returns(true);
            var service = new KafkaConsumerBackgroundService(
                registry,
                new StubKafkaConsumerFactory(consumer),
                services.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<IKafkaProducer>(),
                new StubKafkaTransactionFactory(transaction),
                new KafkaCorrelationContextAccessor(),
                runtimeControl,
                new StreamTopologyRegistry(),
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(2, attempts);
            Assert.Equal(2, transaction.BeginCallCount);
            Assert.Equal(1, transaction.AbortCallCount);
            Assert.Equal(1, transaction.CommitCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
        }

        [Fact]
        public async Task DeadLetterMiddleware_ShouldRestartStreamTransactionBeforePublishing()
        {
            var producer = new CapturingKafkaProducer();
            var transaction = new StubKafkaTransaction(producer, () => { });
            var context = new KafkaContext(
                new ConsumeResult<byte[], byte[]>
                {
                    Topic = "orders",
                    Partition = new Partition(1),
                    Offset = new Offset(3),
                    Message = new Message<byte[], byte[]>
                    {
                        Key = "key"u8.ToArray(),
                        Value = "value"u8.ToArray(),
                        Headers = []
                    }
                },
                producer,
                new ServiceCollection().BuildServiceProvider(),
                CancellationToken.None)
            {
                StreamTransaction = transaction
            };
            var middleware = new DeadLetterMiddleware("orders-dlq", NullLogger<DeadLetterMiddleware>.Instance);

            await middleware.InvokeAsync(context, _ => throw new InvalidOperationException("handler failed"));

            Assert.Equal(1, transaction.AbortCallCount);
            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal("orders-dlq", producer.Topic);
        }

        [Fact]
        public void KafkaTransaction_ShouldSendNextOffsetAndCommit()
        {
            var producer = new StubKafkaTransactionalClient();
            var metadata = Substitute.For<IConsumerGroupMetadata>();
            var consumer = new StubKafkaConsumer(null);
            consumer.GroupMetadata = metadata;
            var transaction = new KafkaTransaction(producer, Substitute.For<IKafkaProducer>());
            var result = new ConsumeResult<byte[], byte[]>
            {
                Topic = "orders",
                Partition = new Partition(2),
                Offset = new Offset(4),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray()
                }
            };

            transaction.Commit(consumer, result);

            Assert.Equal(
                new TopicPartitionOffset(new TopicPartition("orders", new Partition(2)), new Offset(5)),
                Assert.Single(producer.Offsets!));
            Assert.Same(metadata, producer.GroupMetadata);
            Assert.Equal(1, producer.CommitCallCount);
        }

        private static Task InvokeExecuteAsync(KafkaConsumerBackgroundService service, CancellationToken cancellationToken)
        {
            var method = typeof(KafkaConsumerBackgroundService)
                .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            return (Task)method.Invoke(service, [cancellationToken])!;
        }

        private sealed class StubKafkaConsumerFactory(StubKafkaConsumer consumer, params TopicPartition[] assignments) : IKafkaConsumerFactory
        {
            public IKafkaConsumer Create(
                Action<List<TopicPartition>> partitionsAssigned,
                Action<List<TopicPartitionOffset>> partitionsRevoked,
                Action<List<TopicPartitionOffset>> partitionsLost)
            {
                consumer.SetRebalanceCallbacks(partitionsAssigned, partitionsRevoked, partitionsLost, assignments);
                return consumer;
            }
        }

        private sealed class StubKafkaConsumer(Action? onCommit, params ConsumeResult<byte[], byte[]>[] results) : IKafkaConsumer
        {
            private readonly Queue<ConsumeResult<byte[], byte[]>?> _results = new(results);
            private readonly Action? _onCommit = onCommit;
            private readonly HashSet<TopicPartition> _paused = [];
            private Action<List<TopicPartition>>? _partitionsAssigned;
            private Action<List<TopicPartitionOffset>>? _partitionsRevoked;
            private Action<List<TopicPartitionOffset>>? _partitionsLost;
            private IReadOnlyList<TopicPartition> _assignments = [];

            public int CommitCallCount { get; private set; }
            public int CloseCallCount { get; private set; }
            public int DisposeCallCount { get; private set; }
            public Action? OnClose { get; set; }
            public Action? OnDispose { get; set; }
            public Action<TopicPartitionOffset>? OnDefer { get; set; }
            public List<TopicPartition> Resumed { get; } = [];

            public void Defer(TopicPartitionOffset offset)
            {
                _paused.Add(offset.TopicPartition);
                OnDefer!(offset);
            }

            public void Resume(TopicPartition partition)
            {
                _paused.Remove(partition);
                Resumed.Add(partition);
            }

            public Action? OnNextConsume { get; set; }

            public void Enqueue(ConsumeResult<byte[], byte[]>? result) => _results.Enqueue(result);

            public void AssignPartitions(params TopicPartition[] partitions) => _partitionsAssigned!([.. partitions]);

            public void ReleasePartitions(bool lost, params TopicPartitionOffset[] offsets)
                => (lost ? _partitionsLost : _partitionsRevoked)!([.. offsets]);

            public void Subscribe(IEnumerable<string> topics)
            {
                _partitionsAssigned?.Invoke([.. _assignments]);
            }

            public void SetRebalanceCallbacks(
                Action<List<TopicPartition>> partitionsAssigned,
                Action<List<TopicPartitionOffset>> partitionsRevoked,
                Action<List<TopicPartitionOffset>> partitionsLost,
                IReadOnlyList<TopicPartition> assignments)
            {
                _partitionsAssigned = partitionsAssigned;
                _partitionsRevoked = partitionsRevoked;
                _partitionsLost = partitionsLost;
                _assignments = assignments;
            }

            public ConsumeResult<byte[], byte[]>? Consume(TimeSpan timeout)
            {
                var callbacks = OnNextConsume;
                OnNextConsume = null;
                callbacks?.Invoke();
                if (_results.TryPeek(out var result) && result is not null && _paused.Contains(result.TopicPartition))
                {
                    Thread.Sleep(1);
                    return null;
                }
                return _results.Count == 0 ? null : _results.Dequeue();
            }

            public void Commit(ConsumeResult<byte[], byte[]> result)
            {
                CommitCallCount++;
                _onCommit?.Invoke();
            }

            public IConsumerGroupMetadata GroupMetadata { get; set; } = Substitute.For<IConsumerGroupMetadata>();

            public void Close()
            {
                CloseCallCount++;
                OnClose?.Invoke();
            }

            public void Dispose()
            {
                DisposeCallCount++;
                OnDispose?.Invoke();
            }
        }

        private static ConsumeResult<byte[], byte[]> CreateResult(TopicPartition topicPartition, long offset) =>
            new()
            {
                Topic = topicPartition.Topic,
                Partition = topicPartition.Partition,
                Offset = new Offset(offset),
                Message = new Message<byte[], byte[]>
                {
                    Key = "key"u8.ToArray(),
                    Value = "value"u8.ToArray(),
                    Headers = []
                }
            };

        private sealed class StubKafkaTransactionFactory(Func<TopicPartition, IKafkaTransaction> create) : IKafkaTransactionFactory
        {
            private readonly Func<TopicPartition, IKafkaTransaction> _create = create;
            public List<TopicPartition> CreatedFor { get; } = [];

            internal StubKafkaTransactionFactory(IKafkaTransaction transaction) : this(_ => transaction) { }

            public IKafkaTransaction Create(TopicPartition topicPartition)
            {
                CreatedFor.Add(topicPartition);
                return _create(topicPartition);
            }
        }

        private sealed class StubKafkaTransaction(IKafkaProducer producer, Action onCommit) : IKafkaTransaction
        {
            public IKafkaProducer Producer { get; } = producer;
            public int BeginCallCount { get; private set; }
            public int CommitCallCount { get; private set; }
            public int AbortCallCount { get; private set; }
            public int DisposeCallCount { get; private set; }

            public void Begin() => BeginCallCount++;

            public void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result)
            {
                CommitCallCount++;
                onCommit();
            }

            public void Abort() => AbortCallCount++;

            public void Restart()
            {
                Abort();
                Begin();
            }

            public void Dispose()
            {
                DisposeCallCount++;
            }
        }

        private sealed class UnusedKafkaTransaction : IKafkaTransaction
        {
            public IKafkaProducer Producer => throw new NotSupportedException();
            public void Begin() => throw new NotSupportedException();
            public void Commit(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result) => throw new NotSupportedException();
            public void Abort() => throw new NotSupportedException();
            public void Restart() => throw new NotSupportedException();
            public void Dispose() { }
        }

        private sealed class StubKafkaTransactionalClient : IKafkaTransactionalClient
        {
            public IReadOnlyCollection<TopicPartitionOffset>? Offsets { get; private set; }
            public IConsumerGroupMetadata? GroupMetadata { get; private set; }
            public int CommitCallCount { get; private set; }

            public void Begin() { }

            public void SendOffsets(IEnumerable<TopicPartitionOffset> offsets, IConsumerGroupMetadata groupMetadata, TimeSpan timeout)
            {
                Offsets = offsets.ToArray();
                GroupMetadata = groupMetadata;
            }

            public void Commit(TimeSpan timeout) => CommitCallCount++;

            public void Abort(TimeSpan timeout) { }

            public void Flush(TimeSpan timeout) { }

            public void Dispose() { }
        }

        private sealed class CapturingKafkaProducer : IKafkaProducer
        {
            public string? Topic { get; private set; }

            public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
                string topic,
                TKey key,
                TValue value,
                KafkaHeaders? headers = null,
                string? format = null,
                CancellationToken cancellationToken = default)
            {
                Topic = topic;
                return Task.FromResult(new DeliveryResult<byte[], byte[]>());
            }
        }

        private sealed class OrderPayload
        {
            public string? Id { get; set; }
        }
    }
}