using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalKafka.Serialization;
using MinimalKafka.Stream.Aggregate;
using System.Text;

namespace MinimalKafka.Producing;

internal sealed class KafkaMessageProducer(
    IKafkaProducerFactory producerFactory,
    IServiceScopeFactory scopeFactory,
    ILogger<KafkaMessageProducer> logger,
    IKafkaSerializerRegistry serializers,
    ITopicNamingConvention topicNameConvention,
    IKafkaCorrelationContextAccessor correlationContextAccessor
    ) : IKafkaProducer, IDisposable
{
    private readonly IProducer<byte[], byte[]> _producer = producerFactory.Create();

    public async Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
        string topic,
        TKey key,
        TValue value,
        KafkaHeaders? headers = null,
        string? format = null,
        CancellationToken cancellationToken = default)
    {
        return await ProduceAsyncCore(
            _producer,
            topic,
            key,
            value,
            headers,
            format,
            cancellationToken).ConfigureAwait(false);
    }

    internal IKafkaProducer CreateTransactionalProducer(IProducer<byte[], byte[]> producer) =>
        new TransactionalKafkaProducer(this, producer);

    private async Task<DeliveryResult<byte[], byte[]>> ProduceAsyncCore<TKey, TValue>(
        IProducer<byte[], byte[]> producer,
        string topic,
        TKey key,
        TValue value,
        KafkaHeaders? headers,
        string? format,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();

        var topicName = topicNameConvention.Apply(topic);
        var messageHeaders = headers ?? [];

        if (!CorrelationHeaders.ContainsCorrelationId(messageHeaders))
        {
            var inheritedCorrelationId = correlationContextAccessor.CurrentCorrelationId;
            var correlationId = string.IsNullOrWhiteSpace(inheritedCorrelationId)
                ? Guid.NewGuid().ToString("D")
                : inheritedCorrelationId;

            CorrelationHeaders.SetCorrelationId(messageHeaders, correlationId);
        }

        if (!AggregateHeaders.ContainsEventType(messageHeaders))
        {
            AggregateHeaders.SetEventType(messageHeaders, value.GetType().Name);
        }

        // Raw bytes are sent as-is. Other values use the topic format; the schema subject is derived from the physical topic name.
        var keyPayload = key switch
        {
            byte[] bytes => bytes,
            string text => Encoding.UTF8.GetBytes(text),
            _ => await serializers.Get(format)
                .SerializeAsync(key, topicName, messageHeaders, cancellationToken)
                .ConfigureAwait(false)
        };

        var payload = value switch
        {
            byte[] bytes => bytes,
            string text => Encoding.UTF8.GetBytes(text),
            _ => await serializers.Get(format)
                .SerializeAsync(value, topicName, messageHeaders, cancellationToken)
                .ConfigureAwait(false)
        };

        var context = new ProducerContext(topicName, keyPayload, payload, messageHeaders, cancellationToken);

        await using var scope = scopeFactory.CreateAsyncScope();
        var pipeline = ProducerPipelineComposer.Compose(
            context => PublishAsync(producer, context),
            scope.ServiceProvider);

        await pipeline(context).ConfigureAwait(false);
        return context.DeliveryResult
            ?? throw new InvalidOperationException("Producer middleware completed without publishing the message.");
    }

    private async Task PublishAsync(IProducer<byte[], byte[]> producer, ProducerContext context)
    {
        context.DeliveryResult = await producer.ProduceAsync(
            context.Topic,
            new Message<byte[], byte[]>
            {
                Key = context.Key,
                Value = context.Value,
                Headers = context.Headers.AsConfluentHeaders()
            },
            context.CancellationToken).ConfigureAwait(false);

        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Produced Kafka message to {Topic} partition {Partition} at offset {Offset}.",
                context.DeliveryResult.Topic,
                context.DeliveryResult.Partition,
                context.DeliveryResult.Offset);
        }
    }

    private sealed class TransactionalKafkaProducer(
        KafkaMessageProducer messageProducer,
        IProducer<byte[], byte[]> producer) : IKafkaProducer
    {
        public Task<DeliveryResult<byte[], byte[]>> ProduceAsync<TKey, TValue>(
            string topic,
            TKey key,
            TValue value,
            KafkaHeaders? headers = null,
            string? format = null,
            CancellationToken cancellationToken = default) =>
            messageProducer.ProduceAsyncCore(
                producer,
                topic,
                key,
                value,
                headers,
                format,
                cancellationToken);
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(10));
        _producer.Dispose();
    }
}




