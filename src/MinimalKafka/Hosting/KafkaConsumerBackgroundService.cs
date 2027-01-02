using System.Runtime.ExceptionServices;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MinimalKafka.Producing;
using MinimalKafka.Runtime;
using MinimalKafka.Stream;

namespace MinimalKafka.Hosting;

internal sealed class KafkaConsumerBackgroundService(
    TopicRegistry registry,
    IKafkaConsumerFactory consumerFactory,
    IServiceScopeFactory scopeFactory,
    IKafkaProducer producer,
    IKafkaTransactionFactory transactionFactory,
    IKafkaCorrelationContextAccessor correlationContextAccessor,
    IConsumerRuntimeControl runtimeControl,
    StreamTopologyRegistry topologyRegistry,
    ILogger<KafkaConsumerBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan _consumePollingInterval = TimeSpan.FromMilliseconds(250);
    private readonly TopicRegistry _registry = registry;
    private readonly IKafkaConsumerFactory _consumerFactory = consumerFactory;
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly IKafkaProducer _producer = producer;
    private readonly IKafkaTransactionFactory _transactionFactory = transactionFactory;
    private readonly IKafkaCorrelationContextAccessor _correlationContextAccessor = correlationContextAccessor;
    private readonly IConsumerRuntimeControl _runtimeControl = runtimeControl;
    private readonly StreamTopologyRegistry _topologyRegistry = topologyRegistry;
    private readonly StreamTaskManager _streamTasks = new(topologyRegistry);
    private readonly HashSet<TopicPartition> _deferredPartitions = [];
    private readonly HashSet<TopicPartition> _assignedPartitionsToResume = [];
    private readonly ILogger<KafkaConsumerBackgroundService> _logger = logger;
    private StreamStateRecovery? _stateRecovery;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && !HasConfiguredTopics())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), stoppingToken).ConfigureAwait(false);
        }

        if (!HasConfiguredTopics())
        {
            return;
        }

        var topics = ResolveTopics();
        IKafkaConsumer? consumer = null;
        var transactions = new Dictionary<TopicPartition, IKafkaTransaction>();
        Exception? processingFailure = null;

        try
        {
            using (var setupScope = _scopeFactory.CreateScope())
            {
                var options = setupScope.ServiceProvider.GetService<IOptions<KafkaOptions>>()?.Value;
                if (options?.StateRecovery.Enabled == true)
                {
                    options.StateRecovery.Validate(options);
                    if (_topologyRegistry.Topologies.Any(topology => topology.Name is null))
                    {
                        throw new InvalidOperationException("State recovery requires WithTopologyName on every stream topology.");
                    }
                    var storeFactory = setupScope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>() as RecoveringKafkaStoreFactory
                        ?? throw new InvalidOperationException(
                            "State recovery requires configuring the store backend inside AddMinimalKafka.");
                    _stateRecovery = new StreamStateRecovery(options, storeFactory) { TopologyRegistry = _topologyRegistry };
                }
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!_runtimeControl.IsRunning)
                {
                    if (consumer is not null)
                    {
                        var stoppedConsumer = consumer;
                        consumer = null;
                        CloseConsumer(stoppedConsumer, transactions);
                        _logger.LogInformation("Kafka consumer processing stopped and left consumer group.");
                    }

                    await Task.Delay(_consumePollingInterval, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                if (consumer is null)
                {
                    consumer = _consumerFactory.Create(
                        partitions =>
                        {
                            _streamTasks.Assign(partitions);
                            // Kafka can retain a pause across reassignment; resume after the assignment callback completes.
                            _assignedPartitionsToResume.UnionWith(
                                partitions.Where(partition => _streamTasks.HasSource(partition.Topic)));
                        },
                        offsets => ReleasePartitions(offsets, transactions),
                        offsets => ReleasePartitions(offsets, transactions));
                    consumer.Subscribe(topics.Keys);
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation("Subscribed Kafka consumer to topics:{Topics}",
                            Environment.NewLine + "  - " + string.Join(Environment.NewLine + "  - ", topics.Keys));
                    }
                }

                ResumeReadyPartitions(consumer);

                var result = consumer.Consume(_consumePollingInterval);
                if (result is null)
                {
                    continue;
                }

                if (!topics.TryGetValue(result.Topic, out var registration))
                {
                    _logger.LogWarning("Received a message for unmapped Kafka topic {Topic}.", result.Topic);
                    continue;
                }

                if (_streamTasks.HasSource(result.Topic) && !_streamTasks.IsReady(result.TopicPartition))
                {
                    Defer(consumer, result);
                    continue;
                }

                var transaction = registration.UsesKafkaTransactions
                    ? GetTransaction(transactions, result.TopicPartition)
                    : null;

                await using var scope = _scopeFactory.CreateAsyncScope();

                var context = new KafkaContext(
                    result,
                    transaction?.Producer ?? _producer,
                    scope.ServiceProvider,
                    stoppingToken)
                {
                    Format = registration.Format,
                    StreamTransaction = transaction
                };

                var pipeline = CreatePipeline(registration, result, scope.ServiceProvider);
                if (_stateRecovery is not null && _streamTasks.HasSource(result.Topic))
                {
                    context.StreamState = _stateRecovery.CreateMessage(context, consumer);
                }

                using var correlationScope = _correlationContextAccessor.BeginScope(context.CorrelationId);
                if (registration.UsesKafkaTransactions)
                {
                    transaction!.Begin();
                    try
                    {
                        await pipeline(context).ConfigureAwait(false);
                        _streamTasks.PrepareCommit(result);
                        if (context.StreamState is { } state)
                        {
                            await state.FlushAsync(transaction).ConfigureAwait(false);
                        }
                        transaction.Commit(consumer, result);
                        if (context.StreamState is { } committedState)
                        {
                            await committedState.CommitAsync().ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        context.StreamState?.Close();
                        try
                        {
                            transaction.Abort();
                        }
                        catch (Exception abortException)
                        {
                            _logger.LogError(abortException, "Failed to abort Kafka stream transaction.");
                        }

                        throw;
                    }
                }
                else
                {
                    await pipeline(context).ConfigureAwait(false);
                    _streamTasks.PrepareCommit(result);
                    consumer.Commit(result);
                }
            }
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Kafka consumer stopped OperationCanceled.");
        }
        catch (Exception exception)
        {
            processingFailure = exception;
            if (_logger.IsEnabled(LogLevel.Critical))
            {
                _logger.LogCritical(exception, "Kafka consumer stopped after message processing failed.");
            }
            throw;
        }
        finally
        {
            try
            {
                if (consumer is not null)
                {
                    CloseConsumer(consumer, transactions);
                }
            }
            catch (Exception exception) when (processingFailure is not null)
            {
                _logger.LogError(exception, "Failed to close Kafka consumer after processing failed.");
            }
            finally
            {
                try
                {
                    DisposeTransactions(transactions);
                }
                catch (Exception exception) when (processingFailure is not null)
                {
                    _logger.LogError(exception, "Failed to dispose Kafka transactions after processing failed.");
                }
            }
        }
    }

    private IKafkaTransaction GetTransaction(
        Dictionary<TopicPartition, IKafkaTransaction> transactions,
        TopicPartition topicPartition)
    {
        if (transactions.TryGetValue(topicPartition, out var existing))
        {
            return existing;
        }

        var transaction = _transactionFactory.Create(topicPartition);
        transactions.Add(topicPartition, transaction);
        return transaction;
    }

    private void CloseConsumer(
        IKafkaConsumer consumer,
        Dictionary<TopicPartition, IKafkaTransaction> transactions)
    {
        try
        {
            _streamTasks.CloseAll();
            _stateRecovery?.Close();
            _deferredPartitions.Clear();
            _assignedPartitionsToResume.Clear();
        }
        finally
        {
            try
            {
                consumer.Close();
            }
            finally
            {
                try
                {
                    consumer.Dispose();
                }
                finally
                {
                    DisposeTransactions(transactions);
                }
            }
        }
    }

    private void ReleasePartitions(
        List<TopicPartitionOffset> offsets,
        Dictionary<TopicPartition, IKafkaTransaction> transactions)
    {
        var partitions = offsets.Select(offset => offset.TopicPartition).ToArray();
        _streamTasks.Release(partitions);
        _stateRecovery?.Release(partitions);
        _deferredPartitions.ExceptWith(partitions);
        _assignedPartitionsToResume.ExceptWith(partitions);
        DisposeTransactions(transactions, partitions);
    }

    private static void DisposeTransactions(
        Dictionary<TopicPartition, IKafkaTransaction> transactions,
        IEnumerable<TopicPartition>? partitions = null)
    {
        var selected = partitions is null
            ? transactions.Keys.ToArray()
            : partitions.Where(transactions.ContainsKey).Distinct().ToArray();
        Exception? disposalFailure = null;
        foreach (var partition in selected)
        {
            if (!transactions.Remove(partition, out var transaction))
            {
                continue;
            }

            try
            {
                transaction.Dispose();
            }
            catch (Exception exception)
            {
                disposalFailure ??= exception;
            }
        }

        if (disposalFailure is not null)
        {
            ExceptionDispatchInfo.Capture(disposalFailure).Throw();
        }
    }

    // Neither processed nor committed: the message is delivered again once its task exists.
    private void Defer(IKafkaConsumer consumer, ConsumeResult<byte[], byte[]> result)
    {
        consumer.Defer(result.TopicPartitionOffset);
        if (_deferredPartitions.Add(result.TopicPartition))
        {
            _logger.LogWarning(
                "Paused {TopicPartition} until all co-partitioned stream sources are assigned to this consumer.",
                result.TopicPartition);
        }
    }

    private void ResumeReadyPartitions(IKafkaConsumer consumer)
    {
        foreach (var partition in _deferredPartitions.Union(_assignedPartitionsToResume)
                     .Where(_streamTasks.IsReady).ToArray())
        {
            consumer.Resume(partition);
            _deferredPartitions.Remove(partition);
            _assignedPartitionsToResume.Remove(partition);
        }
    }

    private ConsumerDelegate CreatePipeline(
        TopicRegistration registration,
        ConsumeResult<byte[], byte[]> result,
        IServiceProvider services)
    {
        if (!_streamTasks.HasSource(result.Topic))
        {
            return ConsumerPipelineComposer.Compose(registration, services);
        }

        ConsumerDelegate streamHandler = context => _streamTasks.ProcessAsync(result, context);
        var handler = registration.NonStreamHandler is null
            ? streamHandler
            : async context =>
            {
                var ordinary = registration.NonStreamHandler(context);
                var stream = streamHandler(context);
                await Task.WhenAll(ordinary, stream).ConfigureAwait(false);
            };
        var middleware = services.GetServices<MinimalKafka.Middleware.IConsumerMiddleware>()
            .Concat(registration.Middleware.Select(create => create(services)));
        return ConsumerPipelineComposer.Compose(handler, middleware);
    }


    private Dictionary<string, TopicRegistration> ResolveTopics()
    {
        var topics = new Dictionary<string, TopicRegistration>(StringComparer.Ordinal);
        foreach (var registration in _registry.Topics.Values)
        {
            var name = registration.Topic;
            if (!topics.TryAdd(registration.Topic, registration))
            {
                throw new InvalidOperationException(
                    $"Topics '{topics[name].Topic}' and '{registration.Topic}' both resolve to Kafka topic '{name}'.");
            }
        }

        foreach (var sourceTopic in _topologyRegistry.Topologies
                     .SelectMany(topology => topology.Sources)
                     .Select(source => source.Topic))
        {
            if (topics.TryGetValue(sourceTopic, out var registration))
            {
                registration.UsesKafkaTransactions = true;
            }
            else
            {
                topics.Add(sourceTopic, new TopicRegistration(sourceTopic, _ => Task.CompletedTask)
                {
                    UsesKafkaTransactions = true,
                    NonStreamHandler = null
                });
            }
        }

        return topics;
    }

    private bool HasConfiguredTopics() =>
        _registry.Topics.Count > 0 || _topologyRegistry.Topologies.Any(topology => topology.Sources.Count > 0);
}