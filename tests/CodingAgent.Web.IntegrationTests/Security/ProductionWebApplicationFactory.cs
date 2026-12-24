using CodingAgent.Web.IntegrationTests.Smoke;
using Microsoft.AspNetCore.Hosting;

namespace CodingAgent.Web.IntegrationTests.Security;

/// <summary>
/// The web host in the Production environment, as it is deployed. The test default is Development,
/// where <c>MapStaticAssets</c> adds a fallback endpoint for files outside the build manifest.
/// The MCP server (#4982), off by default, is on, so the inventory sees its endpoints too.
/// </summary>
public sealed class ProductionWebApplicationFactory : CustomWebApplicationFactory
{
    private static readonly Dictionary<string, string> McpVariables = new()
    {
        ["Auth__Oidc__Enabled"] = "true",
        ["Auth__Oidc__Issuer"] = "https://idp.example.com/realms/test",
        ["Auth__Oidc__ClientId"] = "coding-agent",
        ["Auth__Oidc__ClientSecret"] = "test-client-secret",
        ["Auth__Mcp__Url"] = "https://pipeline.example.com/mcp",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        foreach (var (name, value) in McpVariables)
            Environment.SetEnvironmentVariable(name, value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var name in McpVariables.Keys)
                Environment.SetEnvironmentVariable(name, null);
        }
        base.Dispose(disposing);
    }
}
