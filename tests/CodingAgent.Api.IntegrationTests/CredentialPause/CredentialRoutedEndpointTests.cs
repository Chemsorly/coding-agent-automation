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
}
