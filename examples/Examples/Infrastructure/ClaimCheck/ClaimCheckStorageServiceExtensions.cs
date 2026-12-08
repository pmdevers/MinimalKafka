using Microsoft.Extensions.Options;
using MinimalKafka.Middleware.ClaimCheck;

namespace Examples.Infrastructure.ClaimCheck;

public static class ClaimCheckStorageServiceExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddClaimCheckStorage()
        {
            services
                .AddOptions<ClaimCheckStorageOptions>()
                .BindConfiguration(ClaimCheckStorageOptions.SectionName);

            services.AddSingleton<IClaimCheckStore>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<ClaimCheckStorageOptions>>();
                return ClaimCheckStoreFactory.GetProvider(sp, options);
            });

            return services;
        }
    }
}
