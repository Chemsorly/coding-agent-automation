using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Spec 062 9.3: the review of a global brain guards every team's lines. A project admin whose repository it happened to
/// start from neither sees nor stops it, nor reads its log.
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class SharedReviewAccessTests(ConnectionsApiFactory api)
{
    /// <summary>A queued review of a brain, as <c>ConsolidationService</c> queues it: a global brain's names no project.</summary>
    private async Task<(Guid RunId, string Project)> ReviewAsync(bool isTheProjectsBrain)
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, isTheProjectsBrain ? project : null, RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: brain.Id);
        await api.Services.GetRequiredService<Pipeline.Interfaces.IConsolidationService>()
            .TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(template.Id), default);
        await using var db = api.CreateDbContext();
        return (await db.WorkItems.Where(w => w.IssueIdentifier == $"BrainConsolidation:{brain.Id}").Select(w => w.Id).SingleAsync(), project);
    }

    private async Task<bool> CanWatchLogAsync(Guid runId, AccessGrant grant) =>
        await api.Services.GetRequiredService<IUiHubAuthorizer>().CanWatchRunAsync(
            new ClaimsPrincipal(new ClaimsIdentity(AccessGrantClaims.ToClaims(grant), "test")), runId, default);

    private static string Cancel(Guid runId) => $"/api/ui/work-items/{runId}/cancel";

    [Fact]
    public async Task AGlobalBrainsReview_IsInvisibleToTheProjectItStartedFrom()
    {
        var (runId, project) = await ReviewAsync(isTheProjectsBrain: false);
        var projectAdmin = api.ProjectAdmin(project);

        (await projectAdmin.GetAsync($"/api/ui/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await projectAdmin.PostAsync(Cancel(runId), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await projectAdmin.PutAsJsonAsync($"/api/ui/work-items/{runId}/priority", new { PriorityWeight = 1 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await projectAdmin.GetStringAsync($"/api/ui/runs?projectId={project}&includeActive=true")).Should().NotContain(runId.ToString());
        (await CanWatchLogAsync(runId, TestUserTokens.Scoped(project, AccessRole.Admin))).Should().BeFalse();
    }

    [Fact]
    public async Task GlobalUsers_SeeIt_AndGlobalOperatorsStopIt()
    {
        var (runId, _) = await ReviewAsync(isTheProjectsBrain: false);

        (await api.ClientFor(TestUserTokens.Global(AccessRole.ReadOnly)).GetAsync($"/api/ui/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CanWatchLogAsync(runId, TestUserTokens.Global(AccessRole.ReadOnly))).Should().BeTrue();
        (await api.ClientFor(TestUserTokens.Global(AccessRole.ReadOnly)).PostAsync(Cancel(runId), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await api.ClientFor(TestUserTokens.Global(AccessRole.Operator)).PostAsync(Cancel(runId), null)).IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public async Task AProjectBrainsReview_IsARunOfThatProject()
    {
        var (runId, project) = await ReviewAsync(isTheProjectsBrain: true);

        (await api.ClientFor(TestUserTokens.Scoped(project, AccessRole.ReadOnly)).GetAsync($"/api/ui/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CanWatchLogAsync(runId, TestUserTokens.Scoped(project, AccessRole.ReadOnly))).Should().BeTrue();
        (await api.ProjectAdmin(await api.ProjectAsync()).GetAsync($"/api/ui/runs/{runId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await api.ProjectAdmin(project).PostAsync(Cancel(runId), null)).IsSuccessStatusCode.Should().BeTrue();
    }
}
