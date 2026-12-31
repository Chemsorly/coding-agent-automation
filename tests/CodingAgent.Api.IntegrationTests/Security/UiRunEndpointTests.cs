using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Security;

/// <summary>
/// Spec 051 2.2a: run history and the work-item lists on the UI surface. Lists follow D3 rule 3:
/// without a project the user needs global read (403), with one, read on it (404). A run's detail
/// is checked against the run's stored project (T3, IDOR between projects R and S). The requests go
/// through the web's real <see cref="UiRunClient"/> and <see cref="UiWorkItemClient"/>, so these
/// tests double as their contract tests.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class UiRunEndpointTests(ApiWebApplicationFactory factory)
{
    // Not ProjectB: UiSurfaceTests expects that one to stay unknown.
    private const string ProjectR = "6f1c2a9e-0000-0000-0000-0000000000f1";
    private const string ProjectS = "6f1c2a9e-0000-0000-0000-0000000000f2";

    private static readonly AccessGrant ReaderOfR = TestUserTokens.Scoped(ProjectR, AccessRole.ReadOnly);
    private static readonly AccessGrant GlobalReader = TestUserTokens.Global(AccessRole.ReadOnly);
    private static readonly AccessGrant OperatorOfR = TestUserTokens.Scoped(ProjectR, AccessRole.Operator);

    private sealed class FixedToken(string token) : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(token);
    }

    private UiRunClient Runs(AccessGrant grant) => new(factory.CreateClient(), new FixedToken(TestUserTokens.For(grant)));

    private UiWorkItemClient WorkItems(AccessGrant grant) => new(factory.CreateClient(), new FixedToken(TestUserTokens.For(grant)));

    private HttpClient Http(AccessGrant grant)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    private async Task<PipelineRunSummary> SeedRunAsync(
        string? projectId, string? agentProfileName = null, string? modelName = null, string? agentEffort = null,
        PipelineRunType runType = PipelineRunType.Implementation)
    {
        var run = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = $"ui-run-{Guid.NewGuid():N}",
            IssueTitle = "UI run",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            ProjectId = projectId,
            AgentProfileName = agentProfileName,
            ModelName = modelName,
            AgentEffort = agentEffort,
            RunType = runType,
        };
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPipelineRunHistoryService>().AddRunSummaryAsync(run, CancellationToken.None);
        return run;
    }

    private Guid SeedWorkItem(string? projectId, WorkItemStatus status)
    {
        var issue = $"ui-wi-{Guid.NewGuid():N}";
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier(issue),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 3600,
            ProjectId = projectId is null ? null : Guid.Parse(projectId),
        };
        using var db = factory.CreateDbContext();
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = issue,
            IssueProviderConfigId = "prov-1",
            Status = status,
            Payload = JsonSerializer.Serialize(request, PipelineJsonOptions.Default),
            AgentSelector = "",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DispatchedAt = status == WorkItemStatus.Pending ? null : DateTimeOffset.UtcNow.AddMinutes(-5),
            ProjectId = projectId is null ? null : Guid.Parse(projectId),
        };
        db.WorkItems.Add(entity);
        db.SaveChanges();
        return entity.Id;
    }

    private void SeedRunWorkItem(Guid id, AgentRouteSnapshot route, string credential)
    {
        var issue = $"ui-fb-{Guid.NewGuid():N}";
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier(issue),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 3600,
            ProjectId = Guid.Parse(ProjectR),
            Route = route,
        };
        using var db = factory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = issue,
            IssueProviderConfigId = "prov-1",
            Status = WorkItemStatus.Succeeded,
            Payload = JsonSerializer.Serialize(request, PipelineJsonOptions.Default),
            AgentSelector = "",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ProjectId = Guid.Parse(ProjectR),
            Credential = credential,
        });
        db.SaveChanges();
    }

    private Guid SeedConsolidationWorkItem(string? projectId, WorkItemStatus status)
    {
        var issue = $"BrainConsolidation:{Guid.NewGuid():N}";
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier(issue),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "",
            TimeoutSeconds = 3600,
            ConsolidationRunType = ConsolidationRunType.BrainConsolidation,
            ConsolidationTemplateId = "tpl-x",
            ConsolidationTemplateName = "Tpl X",
            ProjectId = projectId is null ? null : Guid.Parse(projectId),
        };
        using var db = factory.CreateDbContext();
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            TaskType = WorkItemTaskType.Consolidation,
            IssueIdentifier = issue,
            IssueProviderConfigId = "prov-1",
            Status = status,
            Payload = JsonSerializer.Serialize(request, PipelineJsonOptions.Default),
            AgentSelector = "",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DispatchedAt = status == WorkItemStatus.Pending ? null : DateTimeOffset.UtcNow.AddMinutes(-5),
            ProjectId = projectId is null ? null : Guid.Parse(projectId),
        };
        db.WorkItems.Add(entity);
        db.SaveChanges();
        return entity.Id;
    }

    // ── D3 rule 3: lists ────────────────────────────────────────────────

    [Fact]
    public async Task Lists_WithoutAProject_NeedGlobalRead()
    {
        var scoped = Http(ReaderOfR);
        var global = Http(GlobalReader);

        foreach (var list in new[] { "/api/ui/runs", "/api/ui/work-items/pending", "/api/ui/work-items/active" })
        {
            (await scoped.GetAsync(list)).StatusCode.Should().Be(HttpStatusCode.Forbidden, list);
            (await global.GetAsync(list)).StatusCode.Should().Be(HttpStatusCode.OK, list);
        }
    }

    [IdorCase("GET /api/ui/runs")]
    [IdorCase("GET /api/ui/work-items/pending")]
    [IdorCase("GET /api/ui/work-items/active")]
    [Fact]
    public async Task Lists_OfAnotherProject_AreNotFound()
    {
        var scoped = Http(ReaderOfR);

        foreach (var list in new[] { "/api/ui/runs", "/api/ui/work-items/pending", "/api/ui/work-items/active" })
            (await scoped.GetAsync($"{list}?projectId={ProjectS}")).StatusCode.Should().Be(HttpStatusCode.NotFound, list);
    }

    [Fact]
    public async Task Lists_OfTheUsersProject_ContainOnlyThatProject()
    {
        var runOfR = await SeedRunAsync(ProjectR);
        var runOfS = await SeedRunAsync(ProjectS);
        var pendingOfR = SeedWorkItem(ProjectR, WorkItemStatus.Pending);
        var pendingOfS = SeedWorkItem(ProjectS, WorkItemStatus.Pending);
        var runningOfR = SeedWorkItem(ProjectR, WorkItemStatus.Running);
        var runningOfS = SeedWorkItem(ProjectS, WorkItemStatus.Running);

        var runs = await Runs(ReaderOfR).GetRunHistoryAsync(new RunHistoryQuery(PageSize: 100, ProjectId: ProjectR));
        var pending = await WorkItems(ReaderOfR).GetPendingAsync(100, ProjectR);
        var active = await WorkItems(ReaderOfR).GetActiveAsync(0, ProjectR);

        runs.Items.Select(r => r.RunId).Should().Contain(runOfR.RunId).And.NotContain(runOfS.RunId);
        runs.Items.Should().OnlyContain(r => r.ProjectId == ProjectR);
        runs.Items.Single(r => r.RunId == runOfR.RunId).IssueIdentifier.Value.Should().Be(runOfR.IssueIdentifier.Value);
        pending.Select(w => w.Id).Should().Contain(pendingOfR).And.NotContain(pendingOfS);
        active.Select(w => w.Id).Should().Contain(runningOfR).And.NotContain(runningOfS);
    }

    [Fact]
    public async Task GetRuns_RunTypes_AreBoundFromTheQuery()
    {
        var implementation = await SeedRunAsync(ProjectR);
        var consolidation = await SeedRunAsync(ProjectR, runType: PipelineRunType.Consolidation);

        var runs = await Runs(GlobalReader).GetRunHistoryAsync(
            new RunHistoryQuery(PageSize: 100, ProjectId: ProjectR, RunTypes: [PipelineRunType.Consolidation]));

        runs.Items.Select(r => r.RunId).Should().Contain(consolidation.RunId).And.NotContain(implementation.RunId);
    }

    [Fact]
    public async Task GetRuns_SeveralRunTypes_AreAllBoundFromTheQuery()
    {
        var analysis = await SeedRunAsync(ProjectR, runType: PipelineRunType.DecompositionAnalysis);
        var decomposition = await SeedRunAsync(ProjectR, runType: PipelineRunType.Decomposition);
        var implementation = await SeedRunAsync(ProjectR);

        var runs = await Runs(GlobalReader).GetRunHistoryAsync(new RunHistoryQuery(
            PageSize: 100, ProjectId: ProjectR,
            RunTypes: [PipelineRunType.DecompositionAnalysis, PipelineRunType.Decomposition]));

        runs.Items.Select(r => r.RunId).Should()
            .Contain(analysis.RunId).And.Contain(decomposition.RunId).And.NotContain(implementation.RunId);
    }

    [Fact]
    public async Task RunList_LeavesTheLogTailsOut_AndTheRunDetailKeepsThem()
    {
        var run = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = $"ui-run-{Guid.NewGuid():N}",
            IssueTitle = "UI run",
            FinalStep = PipelineStep.Failed,
            FailureReason = "boom",
            OutputTail = ["line 1", "line 2"],
            PodLogTail = ["pod line"],
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            ProjectId = ProjectR,
        };
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IPipelineRunHistoryService>().AddRunSummaryAsync(run, CancellationToken.None);

        var runs = await Runs(ReaderOfR).GetRunHistoryAsync(new RunHistoryQuery(PageSize: 100, ProjectId: ProjectR));
        var listed = runs.Items.Single(r => r.RunId == run.RunId);
        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        listed.OutputTail.Should().BeNull();
        listed.PodLogTail.Should().BeNull();
        listed.FailureReason.Should().Be("boom");
        detail!.Run.OutputTail.Should().Equal("line 1", "line 2");
        detail.Run.PodLogTail.Should().Equal("pod line");
    }

    [Fact]
    public async Task WorkItemLists_AProjectThatIsNotAGuid_MatchesNothing()
    {
        // Such a scope used to be ignored, which returned every project's work items.
        SeedWorkItem(ProjectS, WorkItemStatus.Pending);
        SeedWorkItem(ProjectS, WorkItemStatus.Running);

        (await WorkItems(GlobalReader).GetPendingAsync(100, "not-a-guid")).Should().BeEmpty();
        (await WorkItems(GlobalReader).GetActiveAsync(0, "not-a-guid")).Should().BeEmpty();
    }

    [Fact]
    public async Task PendingList_TaskTypeConsolidation_ReturnsOnlyConsolidationItems_WithTemplateFields()
    {
        var implementation = SeedWorkItem(projectId: null, WorkItemStatus.Pending);
        var consolidation = SeedConsolidationWorkItem(projectId: null, WorkItemStatus.Pending);

        var result = await WorkItems(GlobalReader).GetPendingAsync(maxResults: 500, taskType: WorkItemTaskType.Consolidation);

        result.Should().OnlyContain(i => i.TaskType == WorkItemTaskType.Consolidation);
        result.Select(i => i.Id).Should().Contain(consolidation).And.NotContain(implementation);

        var dto = result.Single(i => i.Id == consolidation);
        dto.ConsolidationType.Should().Be(ConsolidationRunType.BrainConsolidation);
        dto.ConsolidationTemplateId.Should().Be("tpl-x");
        dto.ConsolidationTemplateName.Should().Be("Tpl X");
    }

    // ── Run detail ──────────────────────────────────────────────────────

    [Fact]
    public async Task RunDetail_NamesTheAgentProfile_Model_AndEffort()
    {
        // Spec 053 req 8.3: as the run recorded them.
        var run = await SeedRunAsync(ProjectR, "Kiro (team pool)", "claude-sonnet-4", "high");

        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        detail.Should().NotBeNull();
        detail!.Run.RunId.Should().Be(run.RunId);
        detail.Agent.Should().Be(new UiRunAgent("Kiro (team pool)", "claude-sonnet-4", "high"));
    }

    [Fact]
    public async Task RunDetail_OfARunFromBeforeAgentRouting_HasOnlyTheModel()
    {
        var run = await SeedRunAsync(ProjectR, modelName: "auto");

        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        detail!.Agent.Should().Be(new UiRunAgent(null, "auto", null));
    }

    private static AgentRouteSnapshot FallbackRoute() =>
        new("p-key", "Claude key", "claude", "sonnet", "auto", AgentRouteSource.GlobalDefault);

    [Fact]
    public async Task RunDetail_OfARunOnItsFallback_HasTheFallbackLine_Spec061Req5_9()
    {
        var run = await SeedRunAsync(ProjectR, "Claude key", "sonnet", "auto");
        SeedRunWorkItem(Guid.Parse(run.RunId),
            FallbackRoute() with
            {
                IsFallback = true,
                FallbackReason = "manual",
                FallbackFrom = "claude-subscription",
            },
            "claude-api-key");

        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        detail!.Agent.FallbackText.Should().Be("Fallback: Claude subscription paused (paused by an operator)");
    }

    [Fact]
    public async Task RunDetail_OfARunThatSwitched_NamesTheStepAndTime_Spec061Req5_9()
    {
        var run = await SeedRunAsync(ProjectR, "Claude key", "sonnet", "auto");
        SeedRunWorkItem(Guid.Parse(run.RunId),
            FallbackRoute() with
            {
                IsFallback = true,
                SwitchedAtStep = "codegen",
                SwitchedAt = new DateTimeOffset(2026, 12, 18, 14, 2, 0, TimeSpan.Zero),
                FallbackReason = "quota_exhausted",
                FallbackFrom = "claude-subscription",
            },
            "claude-api-key");

        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        detail!.Agent.FallbackText.Should()
            .Be("Switched to Claude API key at codegen, 14:02 UTC: Claude subscription refused the call (quota used up)");
    }

    [Fact]
    public async Task RunDetail_OfARunOnItsMainRoute_HasNoFallbackLine_Spec061Req5_9()
    {
        var run = await SeedRunAsync(ProjectR, "Claude key", "sonnet", "auto");
        SeedRunWorkItem(Guid.Parse(run.RunId), FallbackRoute(), "claude-api-key");

        var detail = await Runs(ReaderOfR).GetRunAsync(Guid.Parse(run.RunId));

        detail!.Agent.FallbackText.Should().BeNull();
    }

    [IdorCase("GET /api/ui/runs/{runId:guid}")]
    [Fact]
    public async Task RunDetail_OfAnotherProject_IsNotFound()
    {
        var runOfS = await SeedRunAsync(ProjectS);

        (await Runs(ReaderOfR).GetRunAsync(Guid.Parse(runOfS.RunId))).Should().BeNull();
        (await Http(ReaderOfR).GetAsync($"/api/ui/runs/{runOfS.RunId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RunDetail_WithoutAProject_NeedsGlobalRead()
    {
        var unscoped = await SeedRunAsync(projectId: null);

        (await Runs(ReaderOfR).GetRunAsync(Guid.Parse(unscoped.RunId))).Should().BeNull();
        (await Runs(GlobalReader).GetRunAsync(Guid.Parse(unscoped.RunId))).Should().NotBeNull();
    }

    [Fact]
    public async Task RunDetail_OfAnUnknownRun_IsNotFound()
    {
        (await Runs(GlobalReader).GetRunAsync(Guid.NewGuid())).Should().BeNull();
    }

    // ── 2.2b: actions on one work item ──────────────────────────────────

    private WorkItemEntity Stored(Guid id)
    {
        using var db = factory.CreateDbContext();
        return db.WorkItems.AsQueryable().Single(w => w.Id == id);
    }

    [Fact]
    public async Task Cancel_ByAnOperatorOfTheItemsProject_CancelsIt()
    {
        var queued = SeedWorkItem(ProjectR, WorkItemStatus.Pending);

        await WorkItems(OperatorOfR).CancelAsync(queued);

        Stored(queued).Status.Should().Be(WorkItemStatus.Cancelled);
    }

    [IdorCase("POST /api/ui/work-items/{id:guid}/cancel")]
    [IdorCase("PUT /api/ui/work-items/{id:guid}/priority")]
    [Fact]
    public async Task Actions_OnAnotherProjectsItem_AreNotFound_AndChangeNothing()
    {
        var itemOfS = SeedWorkItem(ProjectS, WorkItemStatus.Pending);

        var cancel = () => WorkItems(OperatorOfR).CancelAsync(itemOfS);
        var priority = () => WorkItems(OperatorOfR).SetPriorityAsync(itemOfS, 900);

        (await cancel.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("404");
        (await priority.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("404");
        Stored(itemOfS).Status.Should().Be(WorkItemStatus.Pending);
    }

    [Fact]
    public async Task Actions_WithReadOnlyAccessToTheItemsProject_AreForbidden()
    {
        // The user operates on R, so the endpoint's AnyOperator policy passes; on S they only read.
        var operatorOfRReaderOfS = new AccessGrant(AccessRole.None,
            new Dictionary<string, AccessRole> { [ProjectR] = AccessRole.Operator, [ProjectS] = AccessRole.ReadOnly }, []);
        var itemOfS = SeedWorkItem(ProjectS, WorkItemStatus.Pending);

        (await Http(operatorOfRReaderOfS).PostAsync($"/api/ui/work-items/{itemOfS}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Http(ReaderOfR).PostAsync($"/api/ui/work-items/{itemOfS}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Stored(itemOfS).Status.Should().Be(WorkItemStatus.Pending);
    }

    [Fact]
    public async Task Actions_OnAnItemWithoutAProject_NeedGlobalOperate()
    {
        var unscoped = SeedWorkItem(projectId: null, WorkItemStatus.Pending);

        var asOperatorOfR = () => WorkItems(OperatorOfR).CancelAsync(unscoped);

        await asOperatorOfR.Should().ThrowAsync<InvalidOperationException>();
        await WorkItems(TestUserTokens.Global(AccessRole.Operator)).SetPriorityAsync(unscoped, 10);
        Stored(unscoped).PriorityWeight.Should().Be(10);
    }

    [Fact]
    public async Task SetPriority_UpdatesAQueuedItem_AndARefusalCarriesTheReason()
    {
        var queued = SeedWorkItem(ProjectR, WorkItemStatus.Pending);
        var running = SeedWorkItem(ProjectR, WorkItemStatus.Running);

        await WorkItems(OperatorOfR).SetPriorityAsync(queued, 700);
        var outOfRange = () => WorkItems(OperatorOfR).SetPriorityAsync(queued, 1001);
        var notQueued = () => WorkItems(OperatorOfR).SetPriorityAsync(running, 700);

        Stored(queued).PriorityWeight.Should().Be(700);
        (await outOfRange.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("between 0 and 1000");
        (await notQueued.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not in Pending status");
    }

    [Fact]
    public async Task Cancel_OfAnUnknownItem_IsNotFound()
    {
        var cancel = () => WorkItems(TestUserTokens.Global(AccessRole.Operator)).CancelAsync(Guid.NewGuid());

        await cancel.Should().ThrowAsync<InvalidOperationException>();
    }

    // ── Closed issue runs ───────────────────────────────────────────────

    // TODO [WARNING] No test exercises the cross-project access filter in GetRunsWithClosedIssues:
    // SeedRunAsync leaves IssueProviderConfigId null, so ClosedIssueService discards the ProjectS run
    // as a non-candidate and the response is empty whether or not the !access.CanRead guard runs; only
    // the 200 status is verified. The shared factory's IProviderFactory is a loose mock, so a regression
    // that answers with another project's closed run is not caught.
    [Fact]
    public async Task ClosedIssues_RunOfAnotherProject_AnswersOk_NotNotFound()
    {
        var runOfS = await SeedRunAsync(ProjectS);

        using var response = await Http(ReaderOfR).PostAsJsonAsync(
            "/api/ui/runs/closed-issues", new UiClosedIssueRunsRequest([runOfS.RunId]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<string[]>()).Should().BeEmpty();
    }

    [Fact]
    public async Task ClosedIssues_MoreThan100RunIds_IsBadRequest()
    {
        var runIds = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid().ToString()).ToList();

        using var response = await Http(ReaderOfR).PostAsJsonAsync(
            "/api/ui/runs/closed-issues", new UiClosedIssueRunsRequest(runIds));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("At most 100 run IDs.");
    }

    [Fact]
    public async Task ClosedIssues_Exactly100RunIds_IsOk()
    {
        var runIds = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString()).ToList();

        using var response = await Http(ReaderOfR).PostAsJsonAsync(
            "/api/ui/runs/closed-issues", new UiClosedIssueRunsRequest(runIds));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<string[]>()).Should().BeEmpty();
    }

    [Fact]
    public async Task ClosedIssues_NullRunIds_IsBadRequest()
    {
        using var response = await Http(ReaderOfR).PostAsJsonAsync(
            "/api/ui/runs/closed-issues", new UiClosedIssueRunsRequest(null!));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("At most 100 run IDs.");
    }

    /// <summary>A failed run and, when <paramref name="itemStatus"/> is given, a work item for the same issue. Returns the run's ID.</summary>
    private async Task<string> SeedFailedRunAsync(
        string projectId, PipelineRunType runType, WorkItemTaskType itemType, WorkItemStatus? itemStatus, string itemProvider = "prov-1")
    {
        var issue = $"ui-again-{Guid.NewGuid():N}";
        var run = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = issue,
            IssueTitle = "UI run",
            IssueProviderConfigId = "prov-1",
            RunType = runType,
            FinalStep = PipelineStep.Failed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-30),
            CompletedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-20),
            ProjectId = projectId,
        };
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IPipelineRunHistoryService>().AddRunSummaryAsync(run, CancellationToken.None);
        if (itemStatus is not { } status)
            return run.RunId;

        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier(issue),
            IssueProviderConfigId = itemProvider,
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = itemType,
            AgentSelector = "",
            TimeoutSeconds = 3600,
            ProjectId = Guid.Parse(projectId),
        };
        await using var db = factory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            TaskType = itemType,
            IssueIdentifier = issue,
            IssueProviderConfigId = itemProvider,
            Status = status,
            Payload = JsonSerializer.Serialize(request, PipelineJsonOptions.Default),
            AgentSelector = "",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DispatchedAt = status == WorkItemStatus.Pending ? null : DateTimeOffset.UtcNow.AddMinutes(-5),
            ProjectId = Guid.Parse(projectId),
        });
        await db.SaveChangesAsync();
        return run.RunId;
    }

    // The test host has no tracker "prov-1", so ClosedIssueService counts every issue as open: each ID in the
    // answers below comes from the check for a queued or running work item.
    [Theory]
    [InlineData(WorkItemStatus.Pending)]
    [InlineData(WorkItemStatus.Dispatched)]
    [InlineData(WorkItemStatus.Running)]
    public async Task ClosedIssues_IssueWorkedOnAgain_IsInTheAnswer(WorkItemStatus status)
    {
        var runId = await SeedFailedRunAsync(ProjectR, PipelineRunType.Implementation, WorkItemTaskType.Implementation, status);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runId])).Should().Equal(runId);
    }

    [Fact]
    public async Task ClosedIssues_ReworkQueuedAgain_IsInTheAnswer()
    {
        var runId = await SeedFailedRunAsync(ProjectR, PipelineRunType.Rework, WorkItemTaskType.Rework, WorkItemStatus.Pending);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runId])).Should().Equal(runId);
    }

    [Fact]
    public async Task ClosedIssues_ApprovedPlanWhosePhase2IsQueued_IsInTheAnswer()
    {
        var runId = await SeedFailedRunAsync(
            ProjectR, PipelineRunType.DecompositionAnalysis, WorkItemTaskType.Decomposition, WorkItemStatus.Pending);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runId])).Should().Equal(runId);
    }

    [Fact]
    public async Task ClosedIssues_EpicReviewWhoseEpicIsQueuedAgain_IsInTheAnswer()
    {
        var runId = await SeedFailedRunAsync(
            ProjectR, PipelineRunType.EpicReview, WorkItemTaskType.Decomposition, WorkItemStatus.Pending);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runId])).Should().Equal(runId);
    }

    [Theory]
    [InlineData(WorkItemStatus.Failed, WorkItemTaskType.Implementation, "prov-1")]
    [InlineData(WorkItemStatus.Running, WorkItemTaskType.Review, "prov-1")]
    [InlineData(WorkItemStatus.Pending, WorkItemTaskType.Implementation, "prov-2")]
    public async Task ClosedIssues_OtherWork_LeavesTheRunListed(WorkItemStatus status, WorkItemTaskType itemType, string itemProvider)
    {
        var runId = await SeedFailedRunAsync(ProjectR, PipelineRunType.Implementation, itemType, status, itemProvider);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runId])).Should().BeEmpty();
    }

    [Fact]
    public async Task ClosedIssues_IssueWorkedOnAgain_OfAnotherProject_StaysHidden()
    {
        var runOfS = await SeedFailedRunAsync(
            ProjectS, PipelineRunType.Implementation, WorkItemTaskType.Implementation, WorkItemStatus.Running);

        (await Runs(ReaderOfR).GetRunsWithClosedIssuesAsync([runOfS])).Should().BeEmpty();
    }
}
