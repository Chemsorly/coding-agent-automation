using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace CodingAgent.Web.Auth;

/// <summary>
/// Registers user authentication for the web UI (Spec 049): a cookie session, the local admin
/// login, OIDC (when enabled), the fallback "authenticated user" policy, the login rate limit and
/// forwarded headers. The web host accepts no API keys; those belong to the Pipeline API.
/// </summary>
internal static class UserAuthenticationRegistration
{
    public const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string LoginRateLimitPolicy = "login";

    public static IServiceCollection AddUserAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthOptions>()
            .Bind(configuration.GetSection(AuthOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>();

        var authentication = services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieScheme;
                options.DefaultChallengeScheme = CookieScheme;
            })
            .AddCookie(CookieScheme);
        if (configuration.GetValue<bool>($"{AuthOptions.SectionName}:Oidc:Enabled"))
            authentication.AddOidcLogin();
        if (McpSignIn.IsEnabled(configuration))
            authentication.AddMcpSignIn();

        // Deferred so the session duration is read from validated options, not at registration.
        services.AddOptions<CookieAuthenticationOptions>(CookieScheme)
            .Configure<IOptions<AuthOptions>>((cookie, auth) => ConfigureCookie(cookie, auth.Value));

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(CookieScheme).RequireAuthenticatedUser().Build());
        services.Configure<AuthorizationOptions>(options => AccessPolicyRegistration.Register(options, CookieScheme));
        services.AddSingleton<IAuthorizationHandler, AccessAuthorizationHandler>();
        services.AddSingleton<IAuthUiInfo, AuthUiInfo>();

        // The antiforgery cookie defaults to no Secure flag; behind the TLS ingress it gets one.
        services.AddAntiforgery(options => options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);

        // Only the static login page renders on the server; it reads the request's user.
        services.AddCascadingAuthenticationState();
        services.AddSingleton<IRbacEvaluator, RbacEvaluator>();

        services.AddRateLimiter(options =>
        {
            options.AddPolicy(LoginRateLimitPolicy, context =>
            {
                var permits = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.LoginRateLimitPerMinute;
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permits,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    });
            });
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Redirect(AuthPaths.Login + "?error=" + LoginErrors.RateLimit);
                return ValueTask.CompletedTask;
            };
        });

        // The web Service is ClusterIP behind the ingress, whose pod IPs are not known in advance.
        // Empty KnownIPNetworks/KnownProxies make the middleware accept any forwarder (as
        // ASPNETCORE_FORWARDEDHEADERS_ENABLED does). ForwardLimit 1 reads only the last
        // X-Forwarded-For entry, the one the ingress adds, so a client cannot choose its rate-limit
        // partition through the ingress; it can only by reaching the pod directly, inside the cluster.
        // Read: client IP (rate-limit partition, logs) and protocol (redirect URI, Secure cookie).
        // The host comes from Host.
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });

        return services;
    }

    private static void ConfigureCookie(CookieAuthenticationOptions cookie, AuthOptions auth)
    {
        cookie.LoginPath = AuthPaths.Login;
        cookie.AccessDeniedPath = AuthPaths.AccessDenied;
        cookie.ReturnUrlParameter = AuthPaths.ReturnUrlParameter;
        cookie.Cookie.Name = "ca_session";
        cookie.Cookie.HttpOnly = true;
        cookie.Cookie.SameSite = SameSiteMode.Lax;
        cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        cookie.ExpireTimeSpan = auth.GetSessionDuration();
        cookie.SlidingExpiration = false;

        // API-style requests (the forwarded /api and /hubs paths, the BFF's own /bff endpoints) get
        // status codes, not an HTML login redirect (spec 052 Req 2.5, 8.2).
        cookie.Events.OnRedirectToLogin = context => RedirectOrStatus(context, AuthPaths.Login, StatusCodes.Status401Unauthorized);
        cookie.Events.OnRedirectToAccessDenied = context => RedirectOrStatus(context, AuthPaths.AccessDenied, StatusCodes.Status403Forbidden);
    }

    private static Task RedirectOrStatus(
        Microsoft.AspNetCore.Authentication.RedirectContext<CookieAuthenticationOptions> context, string target, int statusCode)
    {
        // A request already on the target (e.g. a method /login does not map, such as PUT) gets the
        // status code too: redirecting it to itself would loop.
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs") || path.StartsWithSegments("/bff")
            || path.StartsWithSegments(target))
            context.Response.StatusCode = statusCode;
        else
            context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }
}

/// <summary>Values of the <c>error</c> query parameter of the login page. Never echoed back.</summary>
public static class LoginErrors
{
    public const string Credentials = "credentials";
    public const string RateLimit = "ratelimit";
    public const string Oidc = "oidc";
}
