using System.Net.Http.Headers;
using System.Net.Http.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Issue #4713: the credentials page marks only the credentials the routing table resolves to.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class CredentialRoutedEndpointTests : IClassFixture<CredentialPauseWebApplicationFactory>
{
    private const string Route = "/api/ui/agent-credentials";
    private const string KiroProfileId = "56000000-0000-0000-0000-000000000001";
    private const string OpencodeProfileId = "56000000-0000-0000-0000-000000000002";
    private const string ProjectId = "57000000-0000-0000-0000-000000000001";
    private const string TemplateId = "57000000-0000-0000-0000-000000000002";
    private const string ClaudeKeyProfileId = "56000000-0000-0000-0000-000000000004";
    private readonly CredentialPauseWebApplicationFactory _factory;

    public CredentialRoutedEndpointTests(CredentialPauseWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task RoutedFlag_MarksOnlyCredentialsARouteResolvesTo()
    {
        await _factory.SeedProfilesAsync();
        var ct = CancellationToken.None;
        await _factory.Services.GetRequiredService<AgentRoutingStore>()
            .SaveAsync(AgentRoutingTestData.Routing(KiroProfileId), ct);
        var projects = _factory.Services.GetRequiredService<IProjectStore>();
        await projects.SaveProjectAsync(new PipelineProject { Id = ProjectId, Name = "Routed credentials" }, ct);
        await projects.SaveTemplateAsync(ProjectId, new PipelineJobTemplate
        {
            Id = TemplateId,
            Name = "Routed credentials template",
            IssueProviderId = "issue-test",
            RepoProviderId = "repo-test",
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Implementation] = AgentRoutingTestData.Route(OpencodeProfileId),
            },
        }, ct);

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestUserTokens.For(TestUserTokens.Global(AccessRole.ReadOnly)));

        var page = await client.GetFromJsonAsync<UiAgentCredentialsPage>(Route, PipelineJsonOptions.Default);

        page!.Credentials.Single(c => c.Credential == AgentCredentials.Kiro).Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == AgentCredentials.Opencode).Routed.Should().BeTrue(
            "the template route reaches OpenCode even though the global table only reaches Kiro");
        page.Credentials.Single(c => c.Credential == AgentCredentials.ClaudeSubscription).Routed.Should().BeFalse();
        page.Credentials.Single(c => c.Credential == AgentCredentials.ClaudeApiKey).Routed.Should().BeFalse();
    }

    [Fact]
    public async Task RoutedFlag_MarksTheBackendOfAnOpenCodeRoute_NotThePlainOpenCodeRow()
    {
        var page = await PageForAsync(
            AgentRoutingTestData.Routing(OpencodeProfileId, "commandcode/deepseek/deepseek-v4.1-flash"));

        page.Credentials.Single(c => c.Credential == "opencode:commandcode").Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == AgentCredentials.Opencode).Routed.Should().BeFalse();
    }

    [Fact]
    public async Task RoutedFlag_MarksTheBackendOfTheLightModel()
    {
        var page = await PageForAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute(OpencodeProfileId, "commandcode/deepseek/deepseek-v4.1-flash", "auto", LightModel: "inferx/deepseek-v4.1"),
            LightEnabled = true,
        });

        page.Credentials.Single(c => c.Credential == "opencode:commandcode").Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == "opencode:inferx").Routed.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RoutedFlag_CountsTheFallback_OnlyWhileFallbackRoutesAreOn(bool fallbackEnabled)
    {
        var page = await PageForAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute(KiroProfileId, "auto", "auto", Fallback: new AgentRoute(ClaudeKeyProfileId, "sonnet", "auto")),
            FallbackEnabled = fallbackEnabled,
        });

        page.Credentials.Single(c => c.Credential == AgentCredentials.Kiro).Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == AgentCredentials.ClaudeApiKey).Routed.Should().Be(fallbackEnabled);
    }

    [Fact]
    public async Task RoutedFlag_MarksTheBackendsOfTheFallbacksModelAndLightModel()
    {
        var page = await PageForAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute(KiroProfileId, "auto", "auto",
                Fallback: new AgentRoute(OpencodeProfileId, "commandcode/deepseek/deepseek-v4.1-flash", "auto", LightModel: "inferx/deepseek-v4.1")),
            FallbackEnabled = true,
            LightEnabled = true,
        });

        page.Credentials.Single(c => c.Credential == "opencode:commandcode").Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == "opencode:inferx").Routed.Should().BeTrue();
        page.Credentials.Single(c => c.Credential == AgentCredentials.Opencode).Routed.Should().BeFalse();
    }

    /// <summary>The credentials page with <paramref name="routing"/> as the global table and no repository rows.</summary>
    private async Task<UiAgentCredentialsPage> PageForAsync(Pipeline.Models.AgentRouting routing)
    {
        var ct = CancellationToken.None;
        await _factory.SeedProfilesAsync();
        await _factory.Services.GetRequiredService<AgentRoutingStore>().SaveAsync(routing, ct);
        // The tests share one host, and RoutedFlag_MarksOnlyCredentialsARouteResolvesTo stores a template with its own row:
        // save the same template without rows.
        var projects = _factory.Services.GetRequiredService<IProjectStore>();
        await projects.SaveProjectAsync(new PipelineProject { Id = ProjectId, Name = "Routed credentials" }, ct);
        await projects.SaveTemplateAsync(ProjectId, new PipelineJobTemplate
        {
            Id = TemplateId,
            Name = "Routed credentials template",
            IssueProviderId = "issue-test",
            RepoProviderId = "repo-test",
        }, ct);

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestUserTokens.For(TestUserTokens.Global(AccessRole.ReadOnly)));
        return (await client.GetFromJsonAsync<UiAgentCredentialsPage>(Route, PipelineJsonOptions.Default))!;
    }
}
