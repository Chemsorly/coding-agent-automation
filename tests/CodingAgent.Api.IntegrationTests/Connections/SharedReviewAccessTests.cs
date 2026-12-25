using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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

    [Theory]
    [InlineData("project admin", true, HttpStatusCode.OK)]
    [InlineData("project admin", false, HttpStatusCode.Forbidden)]
    [InlineData("project operator", true, HttpStatusCode.Forbidden)]
    [InlineData("admin of another project", true, HttpStatusCode.Forbidden)]
    [InlineData("global operator", true, HttpStatusCode.OK)]
    [InlineData("global operator", false, HttpStatusCode.OK)]
    public async Task AReview_IsStartedByAdminsOfTheProjectThatOwnsTheBrain_OrByGlobalOperators(string who, bool isOwned, HttpStatusCode expected)
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, isOwned ? project : null, RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: brain.Id);
        var client = who switch
        {
            "project admin" => api.ProjectAdmin(project),
            "project operator" => api.ClientFor(TestUserTokens.Scoped(project, AccessRole.Operator)),
            "admin of another project" => api.ProjectAdmin(await api.ProjectAsync()),
            _ => api.ClientFor(TestUserTokens.Global(AccessRole.Operator)),
        };

        var response = await client.PostAsJsonAsync("/api/ui/consolidation/runs",
            new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, template.Id, AutoDispatch: false), PipelineJsonOptions.Default);

        response.StatusCode.Should().Be(expected);
        await using var db = api.CreateDbContext();
        (await db.WorkItems.CountAsync(w => w.IssueIdentifier == $"BrainConsolidation:{brain.Id}")).Should().Be(expected == HttpStatusCode.OK ? 1 : 0);
    }

    /// <summary>
    /// A project admin can save another brain on the template at the same moment. Under the connection lock the review starts
    /// with the brain that was checked. Creating its job takes the same lock, for everybody, and must not wait for itself.
    /// </summary>
    [Fact]
    public async Task AProjectAdminsReview_StartsUnderTheConnectionLock()
    {
        await using var host = api.WithWebHostBuilder(builder => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(
            builder, services => services.Replace(ServiceDescriptor.Singleton(sp => new ConnectionLock(
                sp.GetRequiredService<IDistributedLockProvider>(), TimeProvider.System, TimeSpan.FromMilliseconds(50))))));
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: brain.Id);
        async Task<HttpStatusCode> StartAsync(AccessGrant grant)
        {
            var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", TestUserTokens.For(grant));
            return (await client.PostAsJsonAsync("/api/ui/consolidation/runs",
                new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, template.Id, AutoDispatch: false), PipelineJsonOptions.Default)).StatusCode;
        }

        await using (await host.Services.GetRequiredService<IDistributedLockProvider>().AcquireAsync(ConnectionLock.LockName))
        {
            (await StartAsync(TestUserTokens.Scoped(project, AccessRole.Admin))).Should().Be(HttpStatusCode.Conflict);
            (await StartAsync(TestUserTokens.Global(AccessRole.Operator))).Should().Be(HttpStatusCode.Conflict);
            await using var db = api.CreateDbContext();
            (await db.WorkItems.CountAsync(w => w.IssueIdentifier == $"BrainConsolidation:{brain.Id}")).Should().Be(0);
        }
        (await StartAsync(TestUserTokens.Scoped(project, AccessRole.Admin))).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ABrainOfAnotherProject_IsNotReviewedThroughAnOwnTemplate()
    {
        var project = await api.ProjectAsync();
        var theirs = await api.ConnectionAsync(ProviderKind.Repository, await api.ProjectAsync(), RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: theirs.Id);

        (await api.ProjectAdmin(project).PostAsJsonAsync("/api/ui/consolidation/runs",
                new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, template.Id, AutoDispatch: false), PipelineJsonOptions.Default))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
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

    /// <summary>
    /// Spec 062 DD8, from the start of the review to what its agent gets: the review starts from a project with secrets, and
    /// they go along only when that project owns the brain, because every project admin can select a global one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAssignmentOfAReview_CarriesProjectSecrets_OnlyWhenTheProjectOwnsTheBrain(bool isTheProjectsBrain)
    {
        var (runId, project) = await ReviewAsync(isTheProjectsBrain);
        await api.Store.SaveProjectAsync(
            (await api.Store.GetProjectByIdAsync(project, default))! with { Secrets = new() { ["DB_PASS"] = "s3cr3t" } }, default);
        await using var db = api.CreateDbContext();
        var payload = await db.WorkItems.Where(w => w.Id == runId).Select(w => w.Payload).SingleAsync();
        // The claim adds the agent from the route.
        var queued = JsonSerializer.Deserialize<JobDistributionRequest>(payload!, PipelineJsonOptions.Default)! with { AgentProviderConfigId = "agent" };

        // The enricher of the test host has no store of its own; the endpoint passes one the same way.
        var message = await api.Services.GetRequiredService<AssignmentEnricher>().InjectProjectSecretsAsync(
            JobAssignmentMessageFactory.BuildJobAssignmentMessage(runId, queued), queued, default, api.Store);

        if (isTheProjectsBrain)
            message.ProjectSecrets.Should().Equal(new Dictionary<string, string> { ["DB_PASS"] = "s3cr3t" });
        else
            message.ProjectSecrets.Should().BeNullOrEmpty();
    }
}
