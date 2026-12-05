using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api;

/// <summary>
/// Options for the status API key authentication handler.
/// </summary>
public sealed class StatusKeyAuthOptions : AuthenticationSchemeOptions
{
    /// <summary>The expected status key. Read from the <c>STATUS_API_KEY</c> environment variable at startup.</summary>
    public string StatusKey { get; set; } = string.Empty;
}

/// <summary>
/// ASP.NET Core authentication handler that validates tokens in the <c>X-Status-Key</c> request
/// header against the configured <c>STATUS_API_KEY</c>. Uses constant-time string comparison via
/// <see cref="CryptographicOperations.FixedTimeEquals"/> to prevent timing attacks.
///
/// This scheme is completely independent of <c>AgentApiKeyAuthHandler</c>: it ignores
/// <c>Authorization</c> and <c>X-Api-Key</c> entirely. Only the <c>X-Status-Key</c> header is
/// evaluated. On success it issues exactly one claim: <c>auth_kind = "status"</c>.
/// </summary>
public sealed class StatusKeyAuthHandler : AuthenticationHandler<StatusKeyAuthOptions>
{
    /// <summary>The name of the HTTP header this handler reads.</summary>
    public const string HeaderName = "X-Status-Key";

    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "StatusKey";

    public StatusKeyAuthHandler(
        IOptionsMonitor<StatusKeyAuthOptions> options,
        ILoggerFactory loggerFactory,
        UrlEncoder encoder)
        : base(options, loggerFactory, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var headerValue = Request.Headers[HeaderName].ToString();
        if (string.IsNullOrEmpty(headerValue))
            return Task.FromResult(AuthenticateResult.NoResult());

        var configuredKey = Options.StatusKey;
        if (string.IsNullOrEmpty(configuredKey))
            return Task.FromResult(AuthenticateResult.Fail("Status API key not configured"));

        // Constant-time comparison to prevent timing attacks.
        // Hash both values to a fixed-size digest before comparing so that
        // CryptographicOperations.FixedTimeEquals cannot leak length information.
        var headerHash = SHA256.HashData(Encoding.UTF8.GetBytes(headerValue));
        var configuredHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));

        if (!CryptographicOperations.FixedTimeEquals(headerHash, configuredHash))
            return Task.FromResult(AuthenticateResult.Fail("Invalid status key"));

        var claims = new[] { new Claim("auth_kind", "status") };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
