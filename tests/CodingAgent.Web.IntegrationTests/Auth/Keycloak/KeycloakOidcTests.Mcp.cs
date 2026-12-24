using System.Net;
using AwesomeAssertions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CodingAgent.Web.IntegrationTests.Auth.Keycloak;

/// <summary>
/// #4982: the MCP SDK's own client signs in the way any MCP client does. It gets a 401 from the web host, reads where the
/// identity provider is, runs the authorization code flow with PKCE there as a pre-registered public client, and calls a tool.
/// </summary>
public partial class KeycloakOidcTests
{
    private static readonly Uri McpRedirect = new("http://localhost:33418/callback");

    private async Task<McpClient> ConnectMcpAsync(string username, string password)
    {
        var endpoint = _fixture.McpFactory.StartAndGetUrl();
        return await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            OAuth = new ClientOAuthOptions
            {
                ClientId = "coding-agent-mcp",
                RedirectUri = McpRedirect,
                AuthorizationCallbackHandler = async (context, _) =>
                {
                    using var driver = Driver();
                    var answer = await driver.SubmitLoginFormAsync(context.AuthorizationUri, username, password);
                    answer.Headers.Location!.ToString().Should().StartWith(McpRedirect.ToString());
                    var query = System.Web.HttpUtility.ParseQueryString(answer.Headers.Location.Query);
                    return new AuthorizationResult { Code = query["code"], State = query["state"], Iss = query["iss"] };
                },
            },
        }));
    }

    private static async Task<string> WhoAmIOverMcpAsync(McpClient client)
    {
        var result = await client.CallToolAsync("whoami");
        return result.Content.OfType<TextContentBlock>().Single().Text;
    }

    [RequiresDockerFact]
    public async Task McpClient_SignsInAtKeycloak_AndReadsAsThatUser()
    {
        if (_fixture.IsDockerUnavailable) return;
        await using var client = await ConnectMcpAsync("alice", "alice-password");

        // alice's group is operator on the project in the UI.
        (await WhoAmIOverMcpAsync(client)).Should().Be($"alice|mcp|none|{KeycloakFixture.PaymentsProjectId}:readonly");
    }

    [RequiresDockerFact]
    public async Task McpClient_OfAGlobalAdmin_IsReadOnly()
    {
        if (_fixture.IsDockerUnavailable) return;
        await using var client = await ConnectMcpAsync("bob", "bob-password");

        (await WhoAmIOverMcpAsync(client)).Should().Be("bob|mcp|readonly|");
    }

    [RequiresDockerFact]
    public async Task McpClient_OfAUserWithoutARole_IsRefused()
    {
        if (_fixture.IsDockerUnavailable) return;

        var connect = () => ConnectMcpAsync("carol", "carol-password");

        (await connect.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
