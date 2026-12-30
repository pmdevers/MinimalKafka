using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MinimalKafka.Producing;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>Registers dispatch of aggregate outbox messages.</summary>
public static class AggregateOutboxExtensions
{
    /// <summary>
    /// Adds an outbox dispatcher for a registered <see cref="IAggregateStore{TKey, TState}"/>.
    /// </summary>
    /// <remarks>The store's dispatch lease coordinates dispatcher instances.</remarks>
    public static IServiceCollection AddAggregateOutbox<TKey, TState>(this IServiceCollection services)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<AggregateOutboxDispatcher<TKey, TState>>();
        return services;
    }
}

internal sealed class AggregateOutboxDispatcher<TKey, TState>(
    IServiceScopeFactory scopeFactory,
    IKafkaProducer producer,
    ILogger<AggregateOutboxDispatcher<TKey, TState>> logger) : BackgroundService
    where TKey : notnull
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await DispatchOnceAsync(stoppingToken).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Aggregate outbox dispatch failed; retrying.");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal async Task<bool> DispatchOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAggregateStore<TKey, TState>>();
        await using var lease = await store.AcquireDispatchLeaseAsync(cancellationToken).ConfigureAwait(false);
        var message = await store.GetPendingAsync(cancellationToken).ConfigureAwait(false);
        if (message is null)
        {
            return false;
        }

        var headers = new KafkaHeaders();
        headers.Set("x-aggregate-outbox-id", message.Id.ToString("D"));
        headers.Set("x-aggregate-revision", message.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(message.CorrelationId))
        {
            headers.Set("x-correlation-id", message.CorrelationId);
        }

        await producer.ProduceAsync(message.Topic, message.Key, message.State, headers,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await store.CompleteAsync(message.Id, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
