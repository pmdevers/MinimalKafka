using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MinimalKafka.Producing;

internal sealed class KafkaProducerFactory(
    IOptions<KafkaOptions> options,
    ILogger<KafkaProducerFactory> logger) : IKafkaProducerFactory
{
    private readonly IOptions<KafkaOptions> _options = options;
    private readonly ILogger<KafkaProducerFactory> _logger = logger;

    public IProducer<byte[], byte[]> Create()
    {
        var handlers = _options.Value.Handlers;

        return BuildProducer(_options.Value.CreateProducerConfig(), handlers);
    }

    public IProducer<byte[], byte[]> CreateTransactional(string transactionalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionalId);
        var config = _options.Value.CreateProducerConfig();
        config.TransactionalId = transactionalId;
        var handlers = _options.Value.Handlers;

        var producer = BuildProducer(config, handlers);
        try
        {
            producer.InitTransactions(TimeSpan.FromSeconds(60));
            return producer;
        }
        catch
        {
            producer.Dispose();
            throw;
        }
    }

    private IProducer<byte[], byte[]> BuildProducer(ProducerConfig config, KafkaConsumerHandlers handlers)
    {
        return new ProducerBuilder<byte[], byte[]>(config)
            .SetKeySerializer(Serializers.ByteArray)
            .SetValueSerializer(Serializers.ByteArray)
            .SetErrorHandler((innerProducer, error) =>
            {
                if (handlers.ErrorHandler == null && _logger.IsEnabled(LogLevel.Error))
                {
                    var errorScope = GetErrorScope(error);
                    _logger.LogError("[{ErrorScope}] {ErrorCode} - {ErrorReason}", errorScope, error.Code, error.Reason);
                }

                handlers.ErrorHandler?.Invoke(innerProducer, error);
            })
            .SetLogHandler((innerProducer, logMessage) => handlers.LogHandler?.Invoke(innerProducer, logMessage))
            .SetOAuthBearerTokenRefreshHandler((innerProducer, config) => handlers.OAuthBearerTokenRefreshHandler?.Invoke(innerProducer, config))
            .SetStatisticsHandler((innerProducer, statistics) => handlers.StatisticsHandler?.Invoke(innerProducer, statistics))
            .Build();
    }

    private static string GetErrorScope(Error error)
    {
        string scope = string.Empty;
        if (error.IsLocalError)
        {
            scope = $"{scope}LOCAL";
        }

        if (error.IsBrokerError)
        {
            scope = $"{scope}BROKER";
        }

        return scope;
    }
}
