using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Moq;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class AddNotificationsRegistrationTests
{
    private static IConfiguration Config(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
            .Build();

    private static ServiceCollection BuildServices(IConfiguration? configuration = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IProjectStore>());
        services.AddSingleton<IDbContextFactory<PipelineDbContext>>(
            new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        services.AddNotifications(configuration ?? Config());
        return services;
    }

    [Fact]
    public void AddNotifications_NotificationsClient_UsesSsrfGuardHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStandardHttpClientPoolDefaults();
        services.AddNotifications(Config());
        using var provider = services.BuildServiceProvider();
        using var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(ApiNotificationServiceExtensions.HttpClientName);

        var handlerTypes = new List<string>();
        var current = handler;
        while (current is DelegatingHandler delegating)
        {
            handlerTypes.Add(current.GetType().Name);
            current = delegating.InnerHandler!;
        }
        handlerTypes.Add(current.GetType().Name);

        handlerTypes.Should().NotContain(name => name.Contains("Logging", StringComparison.Ordinal));
        var sockets = current.Should().BeOfType<SocketsHttpHandler>().Subject;
        sockets.AllowAutoRedirect.Should().BeFalse();
        sockets.ConnectCallback.Should().NotBeNull();
    }

    [Fact]
    public void AddNotifications_PublisherAndHostedServiceAreTheQueue()
    {
        var services = BuildServices();
        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<INotificationPublisher>();
        var hosted = provider.GetServices<IHostedService>().Should().ContainSingle(s => s is NotificationQueue).Subject;

        publisher.Should().BeOfType<NotificationQueue>();
        hosted.Should().BeSameAs(publisher);
    }

    [Fact]
    public void AddNotifications_RegistersBothStores()
    {
        var services = BuildServices();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<INotificationTemplateStore>().Should().BeOfType<NotificationTemplateStore>();
        provider.GetRequiredService<INotificationDeliveryStatusStore>().Should().BeOfType<NotificationDeliveryStatusStore>();
    }

    [Fact]
    public void AddNotifications_BindsDestinationsAndPublicUrl()
    {
        var configuration = Config(new Dictionary<string, string?>
        {
            ["Notifications:Destinations:0:Name"] = "ops",
            ["Notifications:Destinations:0:Type"] = "discord",
            ["Notifications:Destinations:0:Url"] = NotificationTestSupport.DiscordUrl,
            ["Notifications:Destinations:0:Events:0"] = "run.failed",
            ["WebUI:PublicUrl"] = "https://caa.example.com/",
        });
        var services = BuildServices(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<NotificationOptions>>().Value;

        options.Destinations.Should().ContainSingle();
        options.Destinations[0].Name.Should().Be("ops");
        options.Destinations[0].Type.Should().Be("discord");
        options.Destinations[0].Url.Should().Be(NotificationTestSupport.DiscordUrl);
        options.Destinations[0].Events.Should().Equal("run.failed");
        options.PublicUrl.Should().Be("https://caa.example.com");
    }
}
