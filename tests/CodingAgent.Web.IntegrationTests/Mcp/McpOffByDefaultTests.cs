using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Web.IntegrationTests.Smoke;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web.IntegrationTests.Mcp;

/// <summary>#4982: a deployment that does not turn the MCP server on exposes neither the endpoint nor its metadata.</summary>
[Collection("SmokeTests")]
public class McpOffByDefaultTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    [Fact]
    public void WithoutAnMcpUrl_NothingIsMapped()
    {
        factory.CreateClient().Dispose();
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => "/" + (e.RoutePattern.RawText ?? "").TrimStart('/')).ToList();

        routes.Should().Contain("/bff/session", "positive control: the host's endpoints are mapped");
        routes.Should().NotContain(McpRoutes.Endpoint).And.NotContain(McpRoutes.ResourceMetadata);
    }
}
