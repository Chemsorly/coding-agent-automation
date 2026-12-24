using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Common.Auth;
using CodingAgent.Pipeline;
using CodingAgent.Web.Auth;
using CodingAgent.Web.IntegrationTests.Helpers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using ModelContextProtocol.Server;

namespace CodingAgent.Web.IntegrationTests.Auth.Keycloak;

/// <summary>
/// The web host of <see cref="OidcWebApplicationFactory"/> with the MCP server on (#4982), on a real port: an MCP client compares
/// the address it called with the one in the metadata. Behind it stands a small MCP server in place of the Pipeline API, whose
/// tools the API's own tests cover; its one tool answers who the forwarded user token names.
/// </summary>
public sealed class McpKeycloakWebApplicationFactory : OidcWebApplicationFactory
{
    private const string UrlVariable = "Auth__Mcp__Url";

    private readonly int _port;
    private readonly WebApplication _upstream;

    public McpKeycloakWebApplicationFactory(string issuer, int port) : base(issuer)
    {
        _port = port;
        UseKestrel(port);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<WhoAmITool>();
        _upstream = builder.Build();
        _upstream.MapMcp(McpRoutes.Endpoint);
        _upstream.StartAsync().GetAwaiter().GetResult();
    }

    public static string UrlOn(int port) => $"http://127.0.0.1:{port}{McpRoutes.Endpoint}";

    /// <summary>The MCP endpoint; starts the server.</summary>
    public Uri StartAndGetUrl()
    {
        CreateClient().Dispose(); // Kestrel binds its port on the first client
        return new Uri(UrlOn(_port));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        Environment.SetEnvironmentVariable(UrlVariable, UrlOn(_port));
        Environment.SetEnvironmentVariable("PipelineApi__BaseUrl", _upstream.Urls.Single());
        // The test realm runs on plain http.
        builder.ConfigureTestServices(services =>
            services.Configure<JwtBearerOptions>(McpSignIn.Scheme, jwt => jwt.RequireHttpsMetadata = false));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Environment.SetEnvironmentVariable(UrlVariable, null);
            _upstream.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    [McpServerToolType]
    private sealed class WhoAmITool(IHttpContextAccessor http)
    {
        /// <summary>"username|use|global role|project:role,…" of the forwarded user token.</summary>
        [McpServerTool(Name = "whoami")]
        public async Task<string> WhoAmIAsync()
        {
            var token = http.HttpContext!.Request.Headers.Authorization.ToString()["Bearer ".Length..];
            var key = UserTokens.CreateSigningKey(AuthTestEnvironment.UserTokenSigningKey);
            var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, UserTokens.CreateValidationParameters(key));
            if (!result.IsValid)
                return "not a user token";
            var identity = result.ClaimsIdentity;
            var grant = AccessGrantClaims.FromClaims(identity.Claims);
            return string.Join('|',
                identity.FindFirst(UserTokenClaimTypes.Username)?.Value,
                identity.FindFirst(UserTokenClaimTypes.Use)?.Value,
                AccessRoleNames.ToName(grant.GlobalRole),
                string.Join(',', grant.ProjectRoles.Select(p => $"{p.Key}:{AccessRoleNames.ToName(p.Value)}")));
        }
    }
}
