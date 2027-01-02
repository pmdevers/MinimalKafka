using Microsoft.Extensions.Options;
using MinimalKafka;
using MinimalKafka.Stream;

namespace KafkaAdventure.Configuration;

public static class AdventureRecovery
{
    /// <summary>Names a topology only when opt-in stream recovery is enabled.</summary>
    public static StreamSourceBuilder<TKey, TValue> NameIfEnabled<TKey, TValue>(
        IApplicationBuilder app, StreamSourceBuilder<TKey, TValue> source, string name) =>
        app.ApplicationServices.GetService<IConfiguration>() is not null
            && app.ApplicationServices.GetRequiredService<IOptions<KafkaOptions>>().Value.StateRecovery.Enabled
            ? source.WithTopologyName(name)
            : source;
}
