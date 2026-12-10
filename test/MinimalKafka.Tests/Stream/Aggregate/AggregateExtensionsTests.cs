using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using MinimalKafka.Runtime;
using MinimalKafka.Stream.Aggregate;

namespace MinimalKafka.Tests.Stream.Aggregate;

public class AggregateExtensionsTests
{
    [Theory]
    [InlineData(null, "users", "errors", "options.EventsTopic")]
    [InlineData("events", null, "errors", "options.StateTopic")]
    [InlineData("events", "users", null, "options.ErrorTopic")]
    [InlineData(" ", "users", "errors", "options.EventsTopic")]
    [InlineData("events", " ", "errors", "options.StateTopic")]
    [InlineData("events", "users", "\t", "options.ErrorTopic")]
    public void MapProjector_ShouldRejectInvalidTopicsBeforeRegisteringHandler(
        string? eventsTopic,
        string? stateTopic,
        string? errorTopic,
        string parameterName)
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var exception = Assert.ThrowsAny<ArgumentException>(() =>
            app.MapProjector<CounterProjector>(options =>
            {
                options.EventsTopic = eventsTopic!;
                options.StateTopic = stateTopic!;
                options.ErrorTopic = errorTopic!;
            }));

        Assert.Equal(parameterName, exception.ParamName);
        Assert.Empty(provider.GetRequiredService<TopicRegistry>().Topics);
    }

    [Fact]
    public void MapProjector_ShouldRegisterWithExplicitTopicConfiguration()
    {
        using var provider = CreateProvider();
        IApplicationBuilder app = new ApplicationBuilder(provider);

        var builder = app.MapProjector<CounterProjector>(options =>
        {
            options.EventsTopic = "custom-events";
            options.StateTopic = "custom-users";
            options.ErrorTopic = "custom-errors";
        });

        Assert.Equal("custom-events", builder.Topic);
        Assert.Contains("custom-events", provider.GetRequiredService<TopicRegistry>().Topics.Keys);
    }

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddMinimalKafka();
        return services.BuildServiceProvider();
    }
}
