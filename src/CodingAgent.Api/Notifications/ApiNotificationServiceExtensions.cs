using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;

namespace CodingAgent.Api.Notifications;

public static class ApiNotificationServiceExtensions
{
    public const string HttpClientName = "Notifications";

    public static IServiceCollection AddNotifications(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<NotificationOptions>()
            .Bind(configuration.GetSection(NotificationOptions.SectionName))
            .Configure(o => o.PublicUrl = configuration["WebUI:PublicUrl"]?.TrimEnd('/'));

        // Spec 059 DD12: a plain client; NotificationSender owns retries and timeouts. SsrfGuard refuses private
        // addresses and redirects. No HttpClientFactory loggers: their messages carry the request URL.
        services.AddHttpClient(HttpClientName, client => client.Timeout = NotificationSender.ClientTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => SsrfGuard.CreateHandler())
            .RemoveAllLoggers();

        services.AddSingleton(sp => new GlobalNotificationDestinations(
            sp.GetRequiredService<IOptions<NotificationOptions>>().Value, Log.Logger));
        services.AddSingleton<INotificationTemplateStore>(sp => new NotificationTemplateStore(
            sp.GetRequiredService<IDbContextFactory<PipelineDbContext>>()));
        services.AddSingleton<INotificationDeliveryStatusStore>(sp => new NotificationDeliveryStatusStore(
            sp.GetRequiredService<IDbContextFactory<PipelineDbContext>>()));
        services.AddSingleton(sp => new NotificationSender(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new NotificationDeliveryService(
            sp.GetRequiredService<GlobalNotificationDestinations>(),
            sp.GetRequiredService<IProjectStore>(),
            sp.GetRequiredService<INotificationTemplateStore>(),
            sp.GetRequiredService<INotificationDeliveryStatusStore>(),
            sp.GetRequiredService<NotificationSender>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Log.Logger));
        services.AddSingleton(sp => new NotificationQueue(sp.GetRequiredService<NotificationDeliveryService>(), Log.Logger));
        services.AddSingleton<INotificationPublisher>(sp => sp.GetRequiredService<NotificationQueue>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationQueue>());
        return services;
    }
}
