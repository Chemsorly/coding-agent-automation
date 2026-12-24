using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Common.Auth;
using CodingAgent.Pipeline;
using CodingAgent.Web.IntegrationTests.Auth;
using CodingAgent.Web.IntegrationTests.Bff;
using CodingAgent.Web.IntegrationTests.Helpers;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CodingAgent.Web.IntegrationTests.Mcp;

/// <summary>
/// The web host's half of the MCP server (#4982): it tells clients where to sign in, takes only an access token issued for this
/// endpoint, and forwards the call with a read-only user token in its place.
/// </summary>
[Collection("SmokeTests")]
public class McpSignInTests(McpWebApplicationFactory factory) : IClassFixture<McpWebApplicationFactory>
{
    private const string Body = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

    private async Task<(HttpResponseMessage Response, IReadOnlyList<RecordedRequest> Forwarded)> CallAsync(
        string? token, Action<HttpRequestMessage>? change = null, BffClient? client = null)
    {
        using var anonymous = client is null ? factory.Anonymous() : null;
        var request = new HttpRequestMessage(HttpMethod.Post, McpRoutes.Endpoint)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        change?.Invoke(request);

        var before = factory.Api.Requests.Count;
        var response = await (client ?? anonymous!).Http.SendAsync(request);
        return (response, factory.Api.Requests.Skip(before).ToList());
    }

    // ── Discovery ────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutAToken_Is401_AndPointsToTheMetadata_WhichNamesTheIdentityProvider()
    {
        var (response, forwarded) = await CallAsync(token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should()
            .Be("Bearer resource_metadata=\"https://pipeline.example.com/.well-known/oauth-protected-resource/mcp\"");
        forwarded.Should().BeEmpty();

        using var client = factory.Anonymous();
        var metadata = JsonDocument.Parse(await client.Http.GetStringAsync(McpRoutes.ResourceMetadata)).RootElement;
        metadata.GetProperty("resource").GetString().Should().Be(McpWebApplicationFactory.McpUrl);
        metadata.GetProperty("authorization_servers").EnumerateArray().Select(s => s.GetString())
            .Should().Equal(McpWebApplicationFactory.Issuer);
    }

    [Fact]
    public async Task ARefusedToken_AlsoPointsToTheMetadata_SoTheClientSignsInAgain()
    {
        var (response, _) = await CallAsync(factory.AccessToken(lifetime: TimeSpan.FromMinutes(-5)));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain("resource_metadata=").And.Contain("error=\"invalid_token\"");
    }

    // ── The swap ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AValidToken_IsSwappedForAReadOnlyMcpToken_WithTheCallersProjects()
    {
        var accessToken = factory.AccessToken("dana", groups: ["team-a"], lifetime: TimeSpan.FromMinutes(2));

        var (response, forwarded) = await CallAsync(accessToken, r =>
        {
            r.Headers.Add("X-Api-Key", "caller-supplied-key");
            r.Headers.Add("Cookie", "ca_session=caller-supplied-cookie");
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var upstream = forwarded.Should().ContainSingle().Subject;
        upstream.Method.Should().Be("POST");
        upstream.PathAndQuery.Should().Be("/mcp");
        upstream.Body.Should().Be(Body);
        upstream.Headers.Should().NotContainKeys("Cookie", "X-Api-Key");
        upstream.Headers["Authorization"].Should().NotContain(accessToken, "the identity provider's token never leaves the web host");

        var key = UserTokens.CreateSigningKey(AuthTestEnvironment.UserTokenSigningKey);
        var token = upstream.Headers["Authorization"]["Bearer ".Length..];
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, UserTokens.CreateValidationParameters(key));
        result.IsValid.Should().BeTrue(result.Exception?.Message);
        result.ClaimsIdentity.FindFirst(UserTokenClaimTypes.Subject)!.Value.Should().Be("idp-dana");
        result.ClaimsIdentity.FindFirst(UserTokenClaimTypes.Use)!.Value.Should().Be(UserTokenClaimTypes.McpUse);
        var grant = AccessGrantClaims.FromClaims(result.ClaimsIdentity.Claims);
        grant.GlobalRole.Should().Be(AccessRole.None);
        grant.ProjectRoles.Should().Equal(new Dictionary<string, AccessRole>
        {
            [RbacWebApplicationFactory.PaymentsProjectId] = AccessRole.ReadOnly, // team-a is operator in the UI
        });
        result.SecurityToken.ValidTo.Should().BeOnOrBefore(DateTime.UtcNow.AddMinutes(2.5), "it must not outlive the access token by more than the clock skew");
    }

    [Fact]
    public async Task ATokenWithinTheClockSkew_IsStillServed_NotAnsweredAsNoAccess()
    {
        var (response, forwarded) = await CallAsync(factory.AccessToken(lifetime: TimeSpan.FromSeconds(-5)));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a 403 would tell the client it has no access, so it would never renew the token");
        forwarded.Should().ContainSingle();
    }

    [Fact]
    public async Task AUserWithoutARole_Is403_AndNothingIsForwarded()
    {
        var (response, forwarded) = await CallAsync(factory.AccessToken("nobody"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        forwarded.Should().BeEmpty();
    }

    [Fact]
    public async Task AnIdentityProviderUserNamedLikeTheLocalAdmin_IsNotTheLocalAdmin()
    {
        var (response, _) = await CallAsync(factory.AccessToken("admin", subject: "local:admin"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ── Credentials that must not work ───────────────────────────────────────

    public static TheoryData<string> BrokenTokens => new("audience", "issuer", "expired", "other key", "unsigned", "hmac", "no subject", "garbage");

    [Theory]
    [MemberData(nameof(BrokenTokens))]
    public async Task ATokenThatWasNotIssuedForThisEndpoint_Is401_AndNothingIsForwarded(string broken)
    {
        using var rsa = RSA.Create(2048);
        var token = broken switch
        {
            "audience" => factory.AccessToken(audience: "https://another-app.example.com"),
            "issuer" => factory.AccessToken(issuer: "https://evil.example.com"),
            "expired" => factory.AccessToken(lifetime: TimeSpan.FromMinutes(-1)),
            "other key" => factory.AccessToken(credentials: new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256)),
            "unsigned" => factory.AccessToken(signed: false),
            "hmac" => factory.AccessToken(credentials: new SigningCredentials(
                UserTokens.CreateSigningKey(AuthTestEnvironment.UserTokenSigningKey), SecurityAlgorithms.HmacSha256)),
            "no subject" => factory.AccessToken(subject: ""),
            _ => "garbage",
        };

        var (response, forwarded) = await CallAsync(token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        forwarded.Should().BeEmpty();
    }

    [Fact]
    public async Task TheSessionCookie_DoesNotOpenTheMcpServer()
    {
        using var client = await factory.SignInClientAsync("reader");

        var (response, forwarded) = await CallAsync(token: null, client: client);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        forwarded.Should().BeEmpty();
    }

    [Fact]
    public async Task TheAccessToken_DoesNotOpenTheUi()
    {
        using var client = factory.Anonymous();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ui/runs");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.AccessToken());

        var response = await client.Http.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ── Origin ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task APageOfAnotherSite_Is403_AlsoWhenItRebindsTheHostName()
    {
        var (foreign, _) = await CallAsync(factory.AccessToken(), r => r.Headers.Add("Origin", "https://evil.example.com"));
        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var (rebound, forwarded) = await CallAsync(factory.AccessToken(), r =>
        {
            r.Headers.Host = "evil.example.com";
            r.Headers.Add("Origin", "http://evil.example.com");
        });
        rebound.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the check compares with the configured URL, not with the Host header");
        forwarded.Should().BeEmpty();

        var (own, _) = await CallAsync(factory.AccessToken(), r => r.Headers.Add("Origin", "https://pipeline.example.com"));
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
