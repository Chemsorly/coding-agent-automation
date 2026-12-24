using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline;
using CodingAgent.Web.Bff;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace CodingAgent.Web.Auth;

/// <summary>
/// Sign-in for the read-only MCP server (#4982). An MCP client gets an access token for the user from the same identity
/// provider the UI uses and sends it as a bearer token. This host checks it, evaluates the same role bindings, and
/// <see cref="BffForwarding"/> swaps it for a read-only user token, so the identity provider's token never reaches the API.
/// The session cookie is not accepted here, and the access token nowhere else.
/// </summary>
internal static class McpSignIn
{
    public const string Scheme = "McpBearer";

    /// <summary>A valid access token of a user with any role.</summary>
    public const string Policy = "Mcp.AnyAccess";

    /// <summary>
    /// How long after its expiry an access token still counts. The minted token gets the same allowance: without it, a token
    /// accepted here would mint none, and the 403 for that keeps a client from renewing.
    /// </summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    /// <summary>How the metadata says an access token is sent: in the <c>Authorization</c> header only.</summary>
    private static readonly string[] BearerMethods = ["header"];

    /// <summary>Whether the deployment turned the MCP server on; read at registration, before the options are validated.</summary>
    public static bool IsEnabled(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[$"{AuthOptions.SectionName}:{nameof(AuthOptions.Mcp)}:{nameof(McpOptions.Url)}"]);

    public static AuthenticationBuilder AddMcpSignIn(this AuthenticationBuilder builder)
    {
        builder.AddJwtBearer(Scheme, _ => { });

        // Deferred to read validated options.
        builder.Services.AddOptions<JwtBearerOptions>(Scheme)
            .Configure<IOptions<AuthOptions>, ILoggerFactory>((jwt, auth, loggers) =>
                Configure(jwt, auth.Value, loggers.CreateLogger(typeof(McpSignIn).FullName!)));
        builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, policy => policy
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new AccessRequirement(AccessPolicyKind.AnyAccess)));
        return builder;
    }

    private static void Configure(JwtBearerOptions jwt, AuthOptions auth, ILogger logger)
    {
        var provider = auth.Oidc;
        jwt.Authority = provider.Issuer;
        jwt.MapInboundClaims = false;
        jwt.SaveToken = false;
        // The provider signs tokens for other applications too; only one issued for this endpoint counts (RFC 8707).
        jwt.TokenValidationParameters.ValidAudience = auth.Mcp.Url;
        jwt.TokenValidationParameters.ClockSkew = ClockSkew;
        // RFC 9728: the 401 tells the client where to read which identity provider to use.
        jwt.Challenge = $"Bearer resource_metadata=\"{auth.Mcp.Origin}{McpRoutes.ResourceMetadata}\"";

        jwt.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var result = OidcClaimMapper.Map(context.Principal!, provider, context.SecurityToken.ValidTo + ClockSkew);
                if (result.GroupOverage)
                {
                    logger.LogWarning(
                        "MCP caller with OIDC subject '{Subject}' has too many groups for the token (group overage); no groups were received",
                        LogSanitizer.SanitizeForLog(result.Subject));
                }

                if (string.IsNullOrEmpty(result.Subject))
                    context.Fail("The access token names no subject (sub).");
                else
                    context.Principal = result.Principal;
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = context =>
            {
                // The type says what was wrong (expired, audience, issuer, signature); the message can quote the token.
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("MCP access token refused: {Reason}", context.Exception.GetType().Name);
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>
    /// Maps the metadata that MCP clients read to find the identity provider. Anonymous by nature: a client reads it before
    /// it has a token, and the login page's redirect shows the same issuer.
    /// </summary>
    public static IEndpointRouteBuilder MapMcpResourceMetadata(this IEndpointRouteBuilder app)
    {
        app.MapGet(McpRoutes.ResourceMetadata, (IOptions<AuthOptions> auth) => TypedResults.Json(new Dictionary<string, object>
        {
            ["resource"] = auth.Value.Mcp.Url,
            ["authorization_servers"] = new[] { auth.Value.Oidc.Issuer! },
            ["bearer_methods_supported"] = BearerMethods,
            ["resource_name"] = "Coding agent pipeline (read-only)",
        })).AllowAnonymous();
        return app;
    }

    /// <summary>
    /// Refuses a request from a web page of another site with 403, as the MCP transport requires. It compares with the
    /// configured URL and not with the <c>Host</c> header, which a DNS rebinding page controls. MCP clients that are no web
    /// page send no <c>Origin</c>.
    /// </summary>
    public static Task RefuseForeignOrigins(HttpContext context, RequestDelegate next)
    {
        var origin = context.Request.Headers[HeaderNames.Origin];
        var own = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.Mcp.Origin;
        if (origin.Count == 0 || string.Equals(origin.ToString(), own, StringComparison.OrdinalIgnoreCase))
            return next(context);

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
