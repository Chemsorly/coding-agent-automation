using System.Security.Claims;
using System.Security.Cryptography;
using CodingAgent.Web.Auth;
using CodingAgent.Web.IntegrationTests.Bff;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CodingAgent.Web.IntegrationTests.Mcp;

/// <summary>
/// The BFF of <see cref="BffWebApplicationFactory"/> with the MCP server turned on (#4982). A key in this process stands in for
/// the identity provider's; <c>KeycloakOidcTests</c> covers a real one.
/// </summary>
public sealed class McpWebApplicationFactory : BffWebApplicationFactory
{
    public const string McpUrl = "https://pipeline.example.com/mcp";
    public const string Issuer = "https://idp.example.com/realms/test";

    private static readonly Dictionary<string, string> Variables = new()
    {
        ["Auth__Oidc__Enabled"] = "true",
        ["Auth__Oidc__Issuer"] = Issuer,
        ["Auth__Oidc__ClientId"] = "coding-agent",
        ["Auth__Oidc__ClientSecret"] = "test-client-secret",
        ["Auth__Mcp__Url"] = McpUrl,
    };

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key" };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        foreach (var (name, value) in Variables)
            Environment.SetEnvironmentVariable(name, value);
        builder.ConfigureTestServices(services => services.Configure<JwtBearerOptions>(McpSignIn.Scheme, jwt =>
        {
            var provider = new OpenIdConnectConfiguration { Issuer = Issuer };
            provider.SigningKeys.Add(_key);
            jwt.Configuration = provider;
        }));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var name in Variables.Keys)
                Environment.SetEnvironmentVariable(name, null);
        }
        base.Dispose(disposing);
    }

    /// <summary>An access token as the identity provider issues it, unless a test asks for a broken one.</summary>
    public string AccessToken(
        string username = "reader", string[]? groups = null, string? subject = null, string audience = McpUrl, string issuer = Issuer,
        TimeSpan? lifetime = null, SigningCredentials? credentials = null, bool signed = true)
    {
        var expires = DateTime.UtcNow + (lifetime ?? TimeSpan.FromMinutes(5));
        var claims = new List<Claim> { new("sub", subject ?? $"idp-{username}"), new("preferred_username", username) };
        claims.AddRange((groups ?? []).Select(g => new Claim("groups", g)));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = expires.AddMinutes(-10),
            NotBefore = expires.AddMinutes(-10),
            Expires = expires,
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = signed ? credentials ?? new SigningCredentials(_key, SecurityAlgorithms.RsaSha256) : null,
        });
    }
}
