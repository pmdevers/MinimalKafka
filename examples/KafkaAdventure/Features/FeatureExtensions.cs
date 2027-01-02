namespace KafkaAdventure.Features;

public static class FeatureExtensions
{
    extension(WebApplication app)
    {
        public WebApplication MapFeatures()
        {
            app.MapLocationsApi();
            app.MapLocations();
            app.MapAdventure();
            app.MapInput();
            app.MapCommand();
            app.MapOutput();

            return app;
        }
    }
}
