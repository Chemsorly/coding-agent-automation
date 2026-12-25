using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Serilog.Core;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Spec 062 DD3, "Old work": nothing that still knows a connection from before a move or a change of owner may use it, and
/// a refusal writes nothing to the tracker, which may be another team's by now.
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class JobConnectionCheckTests(ConnectionsApiFactory api)
{
    /// <summary>A check that lets every job of a test pass: nothing is stored that it could refuse.</summary>
    internal static JobConnectionCheck AllowsAll()
    {
        var config = new InMemoryConfigurationStore();
        return new JobConnectionCheck(config, config, new ConnectionLog(Logger.None));
    }

    /// <summary>A connection lock that nobody else holds.</summary>
    internal static Infrastructure.Locking.ConnectionLock FreeLock() =>
        new(new AgentRouting.AgentRoutingTestSupport.SemaphoreLockProvider(), TimeProvider.System);

    private const string Text = "The repository or one of its connections is no longer in this project.";

    private WorkItemStore Items => api.Services.GetRequiredService<WorkItemStore>();

    private static JobDistributionRequest Job(
        string? project, PipelineJobTemplate template, WorkItemTaskType type = WorkItemTaskType.Implementation) => new()
    {
        IssueIdentifier = new IssueIdentifier(Guid.NewGuid().ToString("N")), InitiatedBy = "test", TaskType = type, TimeoutSeconds = 60,
        ProjectId = project is null ? null : Guid.Parse(project), RepoProviderConfigId = template.RepoProviderId,
        IssueProviderConfigId = type == WorkItemTaskType.Review ? template.RepoProviderId : template.IssueProviderId,
        BrainProviderConfigId = template.BrainProviderId, PipelineProviderConfigId = template.PipelineProviderId,
        RunId = Guid.NewGuid().ToString()
    };

    private async Task<WorkItemCreateOutcome> CreateAsync(JobDistributionRequest job) => (await Items.CreateAsync(job, default)).Outcome;

    /// <summary>A repository with owned connections in one project.</summary>
    private async Task<(string Project, PipelineJobTemplate Template)> OwnedRepositoryAsync()
    {
        var project = await api.ProjectAsync();
        var brain = await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain);
        var ci = await api.ConnectionAsync(ProviderKind.Pipeline, project);
        return (project, await api.TemplateAsync(project, await api.ConnectionAsync(ProviderKind.Repository, project),
            await api.ConnectionAsync(ProviderKind.Issue, project), brain.Id, ci.Id));
    }

    private async Task<string> MovedToAnotherProjectAsync(PipelineJobTemplate template)
    {
        var target = await api.ProjectAsync("Payments");
        await api.Store.MoveTemplateAsync(target, target, template.Id, default);
        return target;
    }

    // ── Jobs that may be created ────────────────────────────────────────

    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Review)]
    [InlineData(WorkItemTaskType.Decomposition)]
    [InlineData(WorkItemTaskType.Triage)]
    [InlineData(WorkItemTaskType.Consolidation)]
    public async Task EveryTaskType_OnTheProjectsOwnConnections_IsCreated(WorkItemTaskType type)
    {
        var (project, template) = await OwnedRepositoryAsync();

        (await CreateAsync(Job(project, template, type))).Should().Be(WorkItemCreateOutcome.Created);
    }

    [Fact]
    public async Task AnEpicOfTheProjectsTracker_AndABrainReview_AreCreated()
    {
        var (project, template) = await OwnedRepositoryAsync();
        var epics = await api.ConnectionAsync(ProviderKind.Issue, project);
        var global = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);

        (await CreateAsync(Job(project, template, WorkItemTaskType.Decomposition) with { IssueProviderConfigId = epics.Id }))
            .Should().Be(WorkItemCreateOutcome.Created);
        (await CreateAsync(BrainReview(null, global.Id, template))).Should().Be(WorkItemCreateOutcome.Created,
            "a review of a global brain has no project, and the repository it carries does not count");
        (await CreateAsync(BrainReview(project, template.BrainProviderId!, template))).Should().Be(WorkItemCreateOutcome.Created);
    }

    private static JobDistributionRequest BrainReview(string? project, string brain, PipelineJobTemplate carried) =>
        Job(project, carried, WorkItemTaskType.Consolidation) with
        {
            ConsolidationRunType = ConsolidationRunType.BrainConsolidation, BrainProviderConfigId = brain, IssueProviderConfigId = "consolidation"
        };

    /// <summary>One repository can have an enabled and a disabled template in two projects; both projects' jobs are theirs.</summary>
    [Fact]
    public async Task ARepositoryWithATemplateInTwoProjects_ServesBoth_AndNoThird()
    {
        var (one, two, third) = (await api.ProjectAsync(), await api.ProjectAsync(), await api.ProjectAsync());
        var repo = await api.ConnectionAsync(ProviderKind.Repository);
        var template = await api.TemplateAsync(one, repo);
        await api.TemplateAsync(two, repo, enabled: false);

        (await CreateAsync(Job(one, template))).Should().Be(WorkItemCreateOutcome.Created);
        (await CreateAsync(Job(two, template))).Should().Be(WorkItemCreateOutcome.Created);
        (await CreateAsync(Job(third, template))).Should().Be(WorkItemCreateOutcome.Refused);
    }

    [Fact]
    public async Task JobsWithoutAProject_OrOnUnknownConnections_AreCreatedAsBefore()
    {
        var project = await api.ProjectAsync();
        var template = await api.TemplateAsync(project);
        var unknown = new PipelineJobTemplate { Id = "x", Name = "x", RepoProviderId = "gone-repository", IssueProviderId = "gone-tracker" };

        (await CreateAsync(Job(null, template))).Should().Be(WorkItemCreateOutcome.Created);
        (await CreateAsync(Job(project, unknown))).Should().Be(WorkItemCreateOutcome.Created);
    }

    [Fact]
    public async Task ARepeatedRequest_IsAnsweredAsCreated_EvenAfterTheRepositoryMoved()
    {
        var (project, template) = await OwnedRepositoryAsync();
        var job = Job(project, template);
        (await CreateAsync(job)).Should().Be(WorkItemCreateOutcome.Created);
        await MovedToAnotherProjectAsync(template);

        (await CreateAsync(job)).Should().Be(WorkItemCreateOutcome.AlreadyCreated);
    }

    // ── Jobs that may not ───────────────────────────────────────────────

    [Fact]
    public async Task AfterAMove_TheOldProjectsJobIsRefused_AlsoWhileALiveItemExists_AndLogged()
    {
        var (project, template) = await OwnedRepositoryAsync();
        var first = Job(project, template);
        await CreateAsync(first);
        var target = await MovedToAnotherProjectAsync(template);
        var again = first with { RunId = Guid.NewGuid().ToString() };

        (await CreateAsync(again)).Should().Be(WorkItemCreateOutcome.Refused, "a duplicate would put the queue label back");
        (await CreateAsync(Job(target, template))).Should().Be(WorkItemCreateOutcome.Created);

        api.LinesWith(first.IssueIdentifier.Value).Should().Equal(
            $"Work item refused: \"repository in another project\" for \"{first.IssueIdentifier.Value}\", project \"{project}\"");
        await using var db = api.CreateDbContext();
        (await db.WorkItems.CountAsync(w => w.IssueIdentifier == first.IssueIdentifier.Value)).Should().Be(1);
    }

    [Fact]
    public async Task AConnectionThatBelongsToAnotherProjectNow_RefusesTheJob()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync("Payments"));
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: brain.Id);
        await api.Services.GetRequiredService<IConnectionStore>().SetOwnerAsync([brain.Id], other, default);
        var (withProject, without) = (Job(project, template), Job(null, template));

        (await CreateAsync(withProject)).Should().Be(WorkItemCreateOutcome.Refused);
        (await CreateAsync(without)).Should().Be(WorkItemCreateOutcome.Refused, "a job without a project may name no owned connection");
        (await CreateAsync(BrainReview(null, brain.Id, template))).Should().Be(WorkItemCreateOutcome.Refused);

        api.LinesWith(withProject.IssueIdentifier.Value).Should().ContainSingle().Which.Should().Contain("\"connection of another project\"");
        api.LinesWith(without.IssueIdentifier.Value).Should().ContainSingle().Which.Should().EndWith("project \"global\"");
    }

    // ── What the callers make of a refusal ──────────────────────────────

    [Fact]
    public async Task TheEndpoint_Answers422WithTheText_AndTheDistributorSaysRefused()
    {
        var (project, template) = await OwnedRepositoryAsync();
        await MovedToAnotherProjectAsync(template);
        var service = api.CreateClient();
        service.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiWebApplicationFactory.ApiKey);

        var response = await service.PostAsJsonAsync("/api/work-items", Job(project, template), PipelineJsonOptions.Default);
        var distributed = await api.Services.GetRequiredService<IWorkDistributor>().DistributeAsync(Job(project, template), default);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.TextAsync()).Should().Be(Text);
        distributed.Should().Be(new DistributionResult(false, null, Text, Refused: true));
    }

    // ── Re-dispatch and manual start ────────────────────────────────────

    private static PipelineRunSummary Run(string? project, PipelineJobTemplate template) => new()
    {
        RunId = Guid.NewGuid().ToString(), IssueIdentifier = "42", IssueTitle = "Issue 42", FinalStep = PipelineStep.Failed,
        RunType = PipelineRunType.Implementation, IssueProviderConfigId = template.IssueProviderId, RepoProviderConfigId = template.RepoProviderId,
        BrainProviderConfigId = template.BrainProviderId, PipelineProviderConfigId = template.PipelineProviderId, ProjectId = project
    };

    private async Task RedispatchIsRefusedAsync(string? project, PipelineJobTemplate template)
    {
        api.Providers.Invocations.Clear();

        var act = () => api.Services.GetRequiredService<ManualDispatchService>().RedispatchRunAsync(Run(project, template), default);

        (await act.Should().ThrowAsync<DispatchRefusedException>()).WithMessage(Text);
        api.Providers.Invocations.Should().BeEmpty("the tracker is another team's by now: it is not even asked");
    }

    [Fact]
    public async Task ARedispatch_AfterAMove_IsRefused_AndTheTrackerIsNeverAsked()
    {
        var (project, template) = await OwnedRepositoryAsync();
        await MovedToAnotherProjectAsync(template);

        await RedispatchIsRefusedAsync(project, template);
    }

    [Fact]
    public async Task ARedispatch_AfterTheBrainChangedHands_IsRefused()
    {
        var (project, other) = (await api.ProjectAsync(), await api.ProjectAsync());
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, brain: brain.Id);
        await api.Services.GetRequiredService<IConnectionStore>().SetOwnerAsync([brain.Id], other, default);

        await RedispatchIsRefusedAsync(project, template);
    }

    [Fact]
    public async Task ARedispatch_AfterTheProjectWasDeleted_IsRefused()
    {
        var (project, template) = await OwnedRepositoryAsync();
        await api.Store.DeleteProjectAsync(project, default);

        await RedispatchIsRefusedAsync(project, template);
    }

    /// <summary>No template names the repository any more, but the stored connection still holds its push key.</summary>
    [Fact]
    public async Task ARedispatch_AfterTheRepositoryWasRemoved_IsRefused()
    {
        var (project, template) = await OwnedRepositoryAsync();
        await api.Store.DeleteTemplateAsync(project, template.Id, default);

        await RedispatchIsRefusedAsync(project, template);
    }

    [Fact]
    public async Task AManualStart_ThatIsRefused_LeavesTheIssueAlone()
    {
        var (project, template) = await OwnedRepositoryAsync();
        var before = new CodingAgent.Api.Browse.BrowseTemplate(template, await api.Store.GetProjectByIdAsync(project, default));
        await MovedToAnotherProjectAsync(template);
        api.Providers.Invocations.Clear();

        var act = () => api.Services.GetRequiredService<ManualDispatchService>().DispatchIssueAsync(before, "42", default);

        (await act.Should().ThrowAsync<DispatchRefusedException>()).WithMessage(Text);
        api.Providers.Invocations.Should().BeEmpty("its blocking label must not become agent:next");
    }

    // ── A job queued again after a used-up quota ────────────────────────

    private const string Pod = "agent-job-062";

    private async Task<Guid> RunningAsync(JobDistributionRequest job)
    {
        var id = Guid.Parse(job.RunId!);
        await using var db = api.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id, TaskType = job.TaskType, IssueIdentifier = job.IssueIdentifier.Value, IssueProviderConfigId = job.IssueProviderConfigId,
            Status = WorkItemStatus.Running, K8sJobName = Pod, AssignedAgentId = Pod, Payload = JsonSerializer.Serialize(job, PipelineJsonOptions.Default),
            TimeoutSeconds = 60, CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJobQueuedAgain_WhileItsRepositoryWentToAnotherProject_SetsNoLabelAndMakesNoNewJob(bool moved)
    {
        var (project, template) = await OwnedRepositoryAsync();
        var job = Job(project, template);
        var id = await RunningAsync(job);
        var tracker = api.TracksLabels();
        if (moved)
        {
            // The global admin deletes the first team's repository and adds it to another project while its last run ends.
            await api.Store.DeleteTemplateAsync(project, template.Id, default);
            await api.Services.GetRequiredService<IConnectionStore>().SetOwnerAsync(
                [template.RepoProviderId, template.IssueProviderId], await api.ProjectAsync("Payments"), default);
        }

        var handled = await api.Services.GetRequiredService<IProviderFailureHandler>().HandleAsync(
            id, Pod, AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, null, "monthly limit"), default);

        handled.Should().BeTrue();
        await using var db = api.CreateDbContext();
        var pending = await db.WorkItems.CountAsync(w => w.IssueIdentifier == job.IssueIdentifier.Value && w.Status == WorkItemStatus.Pending);
        pending.Should().Be(moved ? 0 : 1);
        tracker.Should().Equal(moved ? [] : [AgentLabels.Next]);
    }
}
