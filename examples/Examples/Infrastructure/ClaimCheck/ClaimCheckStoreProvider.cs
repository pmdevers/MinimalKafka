using Microsoft.Extensions.Options;
using MinimalKafka.Middleware.ClaimCheck;

namespace Examples.Infrastructure.ClaimCheck;

public static class ClaimCheckStoreFactory
{
    public static IClaimCheckStore GetProvider(IServiceProvider serviceProvider, IOptions<ClaimCheckStorageOptions> options)
    {
        var o = options.Value;
        return o.Provider switch
        {
            ClaimCheckStoreProvider.FileSystem => ActivatorUtilities.CreateInstance<FileSystemClaimCheckStore>(serviceProvider),
            ClaimCheckStoreProvider.AzureBlob => new AzureBlobClaimCheckStore(options),
            _ => throw new NotSupportedException($"The claim check store provider '{o.Provider}' is not supported.")
        };
    }
}
