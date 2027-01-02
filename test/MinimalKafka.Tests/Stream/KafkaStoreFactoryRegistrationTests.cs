using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Stream;

namespace MinimalKafka.Tests.Stream;

public sealed class KafkaStoreFactoryRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisabledRecovery_PreservesExternalSingletonInstanceAndOwnership(bool registerInsideCallback)
    {
        var services = Services();
        var external = new TrackingStoreFactory(services.BuildServiceProvider());
        if (!registerInsideCallback)
        {
            services.AddSingleton<IKafkaStoreFactory>(external);
        }
        services.AddMinimalKafka(builder =>
        {
            if (registerInsideCallback)
            {
                builder.Services.AddSingleton<IKafkaStoreFactory>(external);
            }
        });

        var descriptor = services.Last(item => item.ServiceType == typeof(IKafkaStoreFactory));
        Assert.Same(external, descriptor.ImplementationInstance);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Same(external, provider.GetRequiredService<IKafkaStoreFactory>());
        }
        Assert.Equal(0, external.Disposals);
        ((IDisposable)external.ServiceProvider).Dispose();
        external.Dispose();
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void DisabledRecovery_PreservesTypeRegistrationLifetimeAndDisposal(ServiceLifetime lifetime)
    {
        var services = Services();
        services.Add(new ServiceDescriptor(typeof(IKafkaStoreFactory), typeof(TrackingStoreFactory), lifetime));
        services.AddMinimalKafka();
        Assert.Equal(lifetime, services.Last(item => item.ServiceType == typeof(IKafkaStoreFactory)).Lifetime);

        TrackingStoreFactory first;
        TrackingStoreFactory repeated;
        TrackingStoreFactory second;
        using (var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        {
            using (var scope = provider.CreateScope())
            {
                first = Assert.IsType<TrackingStoreFactory>(scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>());
                repeated = Assert.IsType<TrackingStoreFactory>(scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>());
                Assert.Equal(lifetime != ServiceLifetime.Transient, ReferenceEquals(first, repeated));
            }
            Assert.Equal(lifetime == ServiceLifetime.Singleton ? 0 : 1, first.Disposals);
            using (var scope = provider.CreateScope())
            {
                second = Assert.IsType<TrackingStoreFactory>(scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>());
                Assert.Equal(lifetime == ServiceLifetime.Singleton, ReferenceEquals(first, second));
            }
        }
        Assert.Equal(1, first.Disposals);
        Assert.Equal(1, repeated.Disposals);
        Assert.Equal(1, second.Disposals);
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void DisabledRecovery_PreservesCustomFactoryDelegateAndItsResolutionScope(ServiceLifetime lifetime)
    {
        var services = Services();
        var created = new List<TrackingStoreFactory>();
        services.AddMinimalKafka(builder => builder.Services.Add(new ServiceDescriptor(typeof(IKafkaStoreFactory), provider =>
        {
            var factory = new TrackingStoreFactory(provider);
            created.Add(factory);
            return factory;
        }, lifetime)));

        using (var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        {
            using (var scope = provider.CreateScope())
            {
                var first = scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>();
                var repeated = scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>();
                Assert.Equal(lifetime != ServiceLifetime.Transient, ReferenceEquals(first, repeated));
                if (lifetime != ServiceLifetime.Singleton)
                {
                    Assert.Same(scope.ServiceProvider, first.ServiceProvider);
                }
            }
            using (var scope = provider.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>();
            }
        }
        Assert.Equal(lifetime switch
        {
            ServiceLifetime.Singleton => 1,
            ServiceLifetime.Scoped => 2,
            _ => 3
        }, created.Count);
        Assert.All(created, factory => Assert.Equal(1, factory.Disposals));
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public void EnabledRecovery_RejectsNonSingletonFactoryWithoutConstructingIt(ServiceLifetime lifetime)
    {
        var services = Services();
        var constructed = false;
        services.AddMinimalKafka(builder =>
        {
            builder.WithConfiguration(options => options.StateRecovery.Enabled = true);
            builder.Services.Add(new ServiceDescriptor(typeof(IKafkaStoreFactory), provider =>
            {
                constructed = true;
                return new TrackingStoreFactory(provider);
            }, lifetime));
        });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IKafkaStoreFactory>());
        Assert.Contains("singleton", error.Message);
        Assert.False(constructed);
    }

    [Fact]
    public void EnabledRecovery_DecoratesContainerOwnedSingletonFactoryAndDisposesItOnce()
    {
        var services = Services();
        TrackingStoreFactory? local = null;
        services.AddMinimalKafka(builder =>
        {
            builder.WithConfiguration(options => options.StateRecovery.Enabled = true);
            builder.Services.AddSingleton<IKafkaStoreFactory>(provider => local = new TrackingStoreFactory(provider));
        });
        using (var provider = services.BuildServiceProvider())
        {
            var recovered = Assert.IsType<RecoveringKafkaStoreFactory>(provider.GetRequiredService<IKafkaStoreFactory>());
            Assert.Same(local, recovered.Local);
            Assert.Same(recovered, provider.GetRequiredService<IKafkaStoreFactory>());
        }
        Assert.Equal(1, local!.Disposals);
    }

    private static IServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        return services;
    }

    private sealed class TrackingStoreFactory(IServiceProvider serviceProvider) : IKafkaStoreFactory
    {
        public IServiceProvider ServiceProvider { get; } = serviceProvider;
        internal int Disposals { get; private set; }
        public ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId) => throw new NotSupportedException();
        public void Dispose() => Disposals++;
    }
}
