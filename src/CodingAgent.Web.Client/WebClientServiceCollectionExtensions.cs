using CodingAgent.Web.Auth;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web;

/// <summary>
/// Spec 051 5.2: the services of the pages. Spec 052: the browser registers them (<see cref="WebClientHost"/>),
/// adding the <see cref="IUiAccessTokenSource"/>, the <see cref="IRbacEvaluator"/>, the <see cref="IAuthUiInfo"/>
/// and the authentication state; the API contract tests register the UI clients with a real token.
/// </summary>
public static class WebClientServiceCollectionExtensions
{
    /// <param name="apiBaseUrl">The web host's origin, which forwards to the API (browser), or the Pipeline API itself (contract tests).</param>
    public static IServiceCollection AddWebClientServices(this IServiceCollection services, string apiBaseUrl)
    {
        // The signed-in user's access, for rendering (CurrentAccess) and for checks before an action (IAccessGuard).
        services.AddScoped<CurrentAccess>();
        services.AddScoped<IAccessGuard, AccessGuard>();

        // Page-level services, one instance per browser tab.
        services.AddScoped<IFaroService, FaroService>();
        services.AddScoped<NotificationFaroBridge>();
        services.AddScoped<IIssueDrawerService, IssueDrawerService>();
        services.AddScoped<IPrReviewDrawerService, PrReviewDrawerService>();
        services.AddScoped<IEpicDrawerService, EpicDrawerService>();
        services.AddScoped<DispatchDrawers>();
        services.AddScoped<AgentCodingPageService>();
        services.AddScoped<RepositoryPageClients>();
        services.AddScoped<RepositoryPageService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<CockpitState>();
        services.AddScoped<PipelineNames>();
        services.AddScoped<BlockedIssuesService>();

        // One UI hub connection per browser tab (spec 051 D7), with the user's session-long hub token.
        services.AddScoped<IUiHubConnection>(sp => new UiHubConnection(
            new Uri($"{apiBaseUrl.TrimEnd('/')}{CodingAgent.Pipeline.HubRoutes.Ui}"), sp.GetRequiredService<IUiAccessTokenSource>()));

        // The typed clients of the API's UI surface (/api/ui/**, spec 051 D6), as the signed-in user.
        services.AddHttpClient<IUiMeClient, UiMeClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiHealthClient, UiHealthClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiConfigClient, UiConfigClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiSettingsClient, UiSettingsClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiRunClient, UiRunClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiWorkItemClient, UiWorkItemClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiConsolidationClient, UiConsolidationClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiLoopClient, UiLoopClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiCredentialsClient, UiCredentialsClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        services.AddHttpClient<IUiNotificationClient, UiNotificationClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        // Creating several issues on a slow tracker can take longer than the default timeout. No retries:
        // the POSTs are not idempotent (a retried re-run would start a second attempt).
        services.AddHttpClient<IUiTriageClient, UiTriageClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        services.AddHttpClient<IUiAgentClient, UiAgentClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
        // The backlog pages through every enabled issue provider and checks each issue's dependencies.
        services.AddHttpClient<IUiBrowseClient, UiBrowseClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        // A dispatch reads the issue, its comments and the provider configs before it enqueues.
        services.AddHttpClient<IUiDispatchClient, UiDispatchClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        // Launching a chat waits until the pod connects (ChatPodConnectTimeoutSeconds, 120 s by default),
        // so the client allows well above that and the API's own timeout answers first.
        services.AddHttpClient<IUiChatClient, UiChatClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        // Provider checks call GitHub or GitLab from the API.
        services.AddHttpClient<IUiProviderClient, UiProviderClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        services.AddHttpClient<IUiProjectConnectionClient, UiProjectConnectionClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        // Spec 058 DV3: a model list update runs a model-fetch Job; the API waits at most about 295 s (1 s update lock,
        // 60 s start lock, 200 s connect, 30 s answer), and the BFF forwards for 5 minutes, so the client allows that.
        services.AddHttpClient<IUiModelListClient, UiModelListClient>(client =>
        {
            client.BaseAddress = new Uri(apiBaseUrl);
            client.Timeout = TimeSpan.FromMinutes(5);
        });


        return services;
    }
}
