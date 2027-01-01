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
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            await InvokeExecuteAsync(service, cts.Token);

            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal(1, transaction.CommitCallCount);
            Assert.Equal(0, transaction.AbortCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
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
                NullLogger<KafkaConsumerBackgroundService>.Instance);

            var exception = await Assert.ThrowsAsync<TargetInvocationException>(
                () => InvokeExecuteAsync(service, cts.Token));

            Assert.Equal("handler failed", exception.InnerException!.Message);
            Assert.Equal(1, transaction.BeginCallCount);
            Assert.Equal(0, transaction.CommitCallCount);
            Assert.Equal(1, transaction.AbortCallCount);
            Assert.Equal(0, consumer.CommitCallCount);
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

        private sealed class StubKafkaConsumerFactory(StubKafkaConsumer consumer) : IKafkaConsumerFactory
        {
            public IKafkaConsumer Create() => consumer;
        }

        private sealed class StubKafkaConsumer(Action? onCommit, params ConsumeResult<byte[], byte[]>[] results) : IKafkaConsumer
        {
            private readonly Queue<ConsumeResult<byte[], byte[]>?> _results = new(results);
            private readonly Action? _onCommit = onCommit;

            public int CommitCallCount { get; private set; }

            public void Subscribe(IEnumerable<string> topics)
            {
            }

            public ConsumeResult<byte[], byte[]>? Consume(TimeSpan timeout)
                => _results.Count == 0 ? null : _results.Dequeue();

            public void Commit(ConsumeResult<byte[], byte[]> result)
            {
                CommitCallCount++;
                _onCommit?.Invoke();
            }

            public IConsumerGroupMetadata GroupMetadata { get; set; } = Substitute.For<IConsumerGroupMetadata>();

            public void Close()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class StubKafkaTransactionFactory(IKafkaTransaction transaction) : IKafkaTransactionFactory
        {
            public IKafkaTransaction Create() => transaction;
        }

        private sealed class StubKafkaTransaction(IKafkaProducer producer, Action onCommit) : IKafkaTransaction
        {
            public IKafkaProducer Producer { get; } = producer;
            public int BeginCallCount { get; private set; }
            public int CommitCallCount { get; private set; }
            public int AbortCallCount { get; private set; }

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
