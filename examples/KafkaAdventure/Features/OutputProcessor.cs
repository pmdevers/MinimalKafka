using KafkaAdventure.Configuration;
using KafkaAdventure.Domain;
using Microsoft.AspNetCore.SignalR;
using MinimalKafka.Stream;

namespace KafkaAdventure.Features;

public static class OutputProcessor
{
    public static void MapOutput<T>(this T app)
        where T: IApplicationBuilder
    {
        AdventureRecovery.NameIfEnabled(app, app.MapStream<Guid, AppResponse>("game-response"), "adventure-output")
            .Into(async (c, k, v) =>
            {
                var hub = c.RequestServices.GetRequiredService<IHubContext<InputHub>>();
                await hub.Clients.Group(k.ToString()).SendAsync("ReceiveMessage", v.Reponse);
            });
    }
}