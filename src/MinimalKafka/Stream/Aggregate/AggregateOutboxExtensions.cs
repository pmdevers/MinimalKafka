using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MinimalKafka.Producing;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace MinimalKafka.Stream.Aggregate;

/// <summary>Registers dispatch of aggregate outbox messages.</summary>
public static class AggregateOutboxExtensions
{
    /// <summary>
    /// Adds outbox dispatch for a registered <see cref="IAggregateStore{TKey, TState}"/>.
    /// </summary>
    /// <remarks>Projector mappings register dispatch automatically. This method also supports stores
    /// whose pending output must be dispatched without a mapped projector.</remarks>
    public static IServiceCollection AddAggregateOutbox<TKey, TState>(this IServiceCollection services)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(services);
        AddDispatcher(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAggregateOutboxRegistration, AggregateOutboxRegistration<TKey, TState>>());
        return services;
    }

    internal static void AddDispatcher(IServiceCollection services)
    {
        services.TryAddSingleton<AggregateOutboxRegistry>();
        services.AddHostedService<AggregateOutboxDispatcher>();
    }
}

internal interface IAggregateOutboxRegistration
{
    (Type Key, Type State) StoreTypes { get; }
    Task RunAsync(IServiceProvider services, CancellationToken cancellationToken);
}

internal sealed class AggregateOutboxRegistration<TKey, TState> : IAggregateOutboxRegistration
    where TKey : notnull
{
    public (Type Key, Type State) StoreTypes => (typeof(TKey), typeof(TState));

    public Task RunAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        ActivatorUtilities.CreateInstance<AggregateOutboxDispatcher<TKey, TState>>(services).RunAsync(cancellationToken);
}

internal sealed class AggregateOutboxRegistry
{
    private readonly ConcurrentDictionary<(Type Key, Type State), byte> _stores = new();
    private readonly Channel<IAggregateOutboxRegistration> _registrations = Channel.CreateUnbounded<IAggregateOutboxRegistration>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });

    public void Add(IAggregateOutboxRegistration registration)
    {
        if (_stores.TryAdd(registration.StoreTypes, 0))
        {
            _registrations.Writer.TryWrite(registration);
        }
    }

    public IAsyncEnumerable<IAggregateOutboxRegistration> ReadAllAsync(CancellationToken cancellationToken) =>
        _registrations.Reader.ReadAllAsync(cancellationToken);
}

internal sealed class AggregateOutboxDispatcher(
    AggregateOutboxRegistry registry,
    IEnumerable<IAggregateOutboxRegistration> explicitRegistrations,
    IServiceProvider services,
    ILogger<AggregateOutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var registration in explicitRegistrations)
        {
            registry.Add(registration);
        }

        var workers = new List<Task>();
        try
        {
            await foreach (var registration in registry.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                workers.Add(RunWorkerAsync(registration, stoppingToken));
            }
        }
        catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogDebug(exception, "Aggregate outbox dispatcher stopping.");
        }
        finally
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task RunWorkerAsync(IAggregateOutboxRegistration registration, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await registration.RunAsync(services, stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Aggregate outbox dispatcher for {KeyType} and {StateType} failed; retrying.",
                    registration.StoreTypes.Key, registration.StoreTypes.State);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }
}

internal sealed class AggregateOutboxDispatcher<TKey, TState>(
    IServiceScopeFactory scopeFactory,
    IKafkaProducer producer,
    ILogger<AggregateOutboxDispatcher<TKey, TState>> logger)
    where TKey : notnull
{
    internal async Task RunAsync(CancellationToken stoppingToken)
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
