using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.AgentCapacity;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Ui;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Spec 056 DD7, req 4.1, 4.3, 4.6 (tasks 4.6, 4.7): derived hold texts for items the loop never sent, and the pause
/// text on routing rows and capacity rows.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class HoldVisibilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 6, 26, 0, TimeSpan.Zero);
    private readonly AgentRoutingTestSupport.InMemoryFactory _db = new(Guid.NewGuid().ToString());
    private readonly SettableAgentJobs _jobs = new();

    private static readonly JobTemplateStore Templates = JobTemplateStore.LoadFromYaml("""
        - labels: "kiro,dotnet"
          image: "agent:test"
          providerType: "kiro"
          maxConcurrent: 1
        - labels: "claude"
          image: "agent:test"
          providerType: "claude"
        """);

    private static readonly AgentProfile Kiro = AgentRoutingTestData.Profile("p-kiro", "kiro,dotnet", "Kiro");
    private static readonly AgentProfile ClaudeKey = AgentRoutingTestData.Profile(
        "p-claude", "claude", "Claude key", settings: new Dictionary<string, string> { ["authMode"] = "apiKey" });

    private CredentialPauseStore Pauses() =>
        new(_db, new AgentRoutingTestSupport.SemaphoreLockProvider(), new SettableTime(Now), Serilog.Core.Logger.None);

    private AgentCapacityReader Reader(
        int helmGlobal = 0, IReadOnlyList<AgentProfile>? profiles = null, JobTemplateStore? templates = null,
        IReadOnlyList<PipelineJobTemplate>? projectTemplates = null, Mock<IAgentProfileStore>? profileStoreMock = null)
    {
        var profileStore = profileStoreMock ?? new Mock<IAgentProfileStore>();
        profileStore.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profiles ?? [Kiro, ClaudeKey]);
        var projects = new Mock<IProjectStore>();
        projects.Setup(p => p.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projectTemplates ?? Array.Empty<PipelineJobTemplate>());
        var effectiveTemplates = templates ?? Templates;
        return new AgentCapacityReader(
            _jobs, effectiveTemplates, new DispatchServiceOptions { Namespace = "test", MaxConcurrentAgents = helmGlobal },
            new AgentCapacityStore(_db), Serilog.Core.Logger.None,
            new CredentialPageSources(Pauses(), profileStore.Object, new AgentRoutingStore(_db), projects.Object, effectiveTemplates));
    }

    private static V1Job RunJob(string label) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Labels = new Dictionary<string, string> { ["caa/agent-selector"] = label, ["caa/work-item-id"] = Guid.NewGuid().ToString() },
        },
        Status = new V1JobStatus(),
    };

    private static PendingWorkItemDto Item(string selector, string? credential, string? holdReason = null, string? holdText = null) => new()
    {
        Id = Guid.NewGuid(),
        IssueIdentifier = "1",
        IssueProviderConfigId = "ip",
        TaskType = WorkItemTaskType.Implementation,
        CreatedAt = Now,
        AgentSelector = selector,
        RetryCount = 0,
        TimeoutSeconds = 3600,
        Credential = credential,
        HoldReason = holdReason,
        HoldText = holdText,
    };

    private async Task PauseAsync(string credential) =>
        await Pauses().PauseAsync(new AgentCredentialPause(
            credential, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto, Now, null, "limit"), CancellationToken.None);

    private DispatchLifecycleService Lifecycle(IReadOnlyList<string>? pvcPool = null) =>
        new(Mock.Of<IKubernetesJobClient>(),
            new WorkItemTransitionService(_db, NullLogger<WorkItemTransitionService>.Instance),
            new DispatchServiceOptions { Namespace = "test", KiroPvcPool = [.. pvcPool ?? []] },
            Serilog.Core.Logger.None);

    private DispatchWorkItemService Service(IAgentStartGate gate)
    {
        var transitions = new WorkItemStatusTransitionService(
            new WorkItemTransitionService(_db, NullLogger<WorkItemTransitionService>.Instance),
            Mock.Of<IRunLifecycleManager>(),
            NullLogger<WorkItemStatusTransitionService>.Instance);
        return new DispatchWorkItemService(
            gate,
            new QueueLabelGuard(
                Mock.Of<IProviderConfigStore>(),
                Mock.Of<IProviderFactory>(),
                transitions,
                TimeProvider.System,
                Serilog.Core.Logger.None));
    }

    // DD7: a paused credential first, then the global limit, then the template limit; a stored hold wins.
    [Fact]
    public async Task Derive_PausedCredential_ThenTemplateLimit_StoredHoldWins()
    {
        await PauseAsync(AgentCredentials.ClaudeApiKey);
        _jobs.Jobs.Add(RunJob("dotnet.kiro"));
        var items = new List<PendingWorkItemDto>
        {
            Item("claude", AgentCredentials.ClaudeApiKey),
            Item("dotnet,kiro", AgentCredentials.Kiro),
            Item("dotnet,kiro", AgentCredentials.Kiro, HoldReasons.NoRoute, "stored text"),
            Item("", null),
        };

        var derived = await PendingHoldTexts.DeriveAsync(items, new PendingHoldSources(Reader(), Pauses()), CancellationToken.None);

        derived[0].HoldText.Should().Be("Claude API key paused — quota used up, since 2026-11-02 06:26 UTC");
        derived[1].HoldText.Should().Be("All agents busy");
        derived[2].HoldText.Should().Be("stored text");
        derived[3].HoldText.Should().BeNull("an item never resolved has nothing to derive from");
        derived[1].HoldReason.Should().BeNull("a derived text is no stored hold");
    }

    [Fact]
    public async Task Derive_GlobalLimit_AppliesToEveryUnheldItem()
    {
        _jobs.Jobs.Add(RunJob("claude"));

        var derived = await PendingHoldTexts.DeriveAsync(
            [Item("claude", AgentCredentials.ClaudeApiKey)], new PendingHoldSources(Reader(helmGlobal: 1), Pauses()), CancellationToken.None);

        derived[0].HoldText.Should().Be("All agents busy");
    }

    // req 4.6: a Capacity row shows the pause of the credentials its profiles use.
    [Fact]
    public async Task CapacityRows_CarryThePauseTextOfTheirCredential()
    {
        await PauseAsync(AgentCredentials.Kiro);

        var page = await Reader().ReadPageAsync(CancellationToken.None);

        page.Templates.Single(r => r.TemplateKey == "dotnet,kiro").CredentialPausedText.Should().StartWith("Kiro paused");
        page.Templates.Single(r => r.TemplateKey == "claude").CredentialPausedText.Should().BeNull();
    }

    // The Scheduler's gauge status does not carry pause texts, so it must not load them.
    [Fact]
    public async Task CapacityStatus_ReadsNoPauseTexts()
    {
        await PauseAsync(AgentCredentials.Kiro);
        var profileStore = new Mock<IAgentProfileStore>();
        var reader = Reader(profileStoreMock: profileStore);

        await reader.ReadStatusAsync(CancellationToken.None);

        profileStore.Verify(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()), Times.Never);

        await reader.ReadPageAsync(CancellationToken.None);

        profileStore.Verify(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // Spec 061 S17: a Capacity row shows the pause of an OpenCode backend its route uses.
    [Fact]
    public async Task CapacityRows_CarryThePauseOfAnOpenCodeBackendTheirRoutesUse_Spec061S17()
    {
        var templates = JobTemplateStore.LoadFromYaml("""
            - labels: "opencode"
              image: "agent:test"
              providerType: "opencode"
            """);
        var profile = AgentRoutingTestData.Profile("p-oc", "opencode", "OpenCode");
        await AgentRoutingTestData.SeedRoutingAsync(_db, AgentRoutingTestData.Routing("p-oc", "commandcode/deepseek/deepseek-v4.1-flash"));
        await PauseAsync("opencode:commandcode");

        var page = await Reader(profiles: [profile], templates: templates).ReadPageAsync(CancellationToken.None);

        page.Templates.Single(r => r.TemplateKey == "opencode").CredentialPausedText.Should()
            .StartWith("OpenCode · commandcode paused");
    }

    // Spec 061 S17: a Capacity row shows the pause of a credential a repository route uses.
    [Fact]
    public async Task CapacityRows_CarryThePauseOfARepositoryRouteCredential_Spec061S17()
    {
        var templates = JobTemplateStore.LoadFromYaml("""
            - labels: "opencode"
              image: "agent:test"
              providerType: "opencode"
            """);
        var profile = AgentRoutingTestData.Profile("p-oc", "opencode", "OpenCode");
        var projectTemplates = new[]
        {
            new PipelineJobTemplate
            {
                Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r",
                AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
                {
                    [WorkItemTaskType.Implementation] =
                        AgentRoutingTestData.Route("p-oc", "commandcode/deepseek/deepseek-v4.1-flash"),
                },
            },
        };
        await PauseAsync("opencode:commandcode");

        var page = await Reader(profiles: [profile], templates: templates, projectTemplates: projectTemplates)
            .ReadPageAsync(CancellationToken.None);

        page.Templates.Single(r => r.TemplateKey == "opencode").CredentialPausedText.Should()
            .StartWith("OpenCode · commandcode paused");
    }

    // req 4.3: a routing row whose credential is paused says so.
    [Fact]
    public void ResolvedRoutes_MarkARowWhoseCredentialIsPaused()
    {
        var template = new PipelineJobTemplate { Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r" };
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeApiKey, CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "", PausedBy: "alice");

        var routes = ResolvedRoutes.For(
            [template], AgentRoutingTestData.Routing("p-claude"), [Kiro, ClaudeKey], Templates.ToolsByKey(), [pause]);

        routes["t1"].Should().OnlyContain(r => r.CredentialPausedText == "Claude API key paused — paused by alice, since 2026-11-02 06:26 UTC");
        ResolvedRoutes.For([template], AgentRoutingTestData.Routing("p-kiro"), [Kiro, ClaudeKey], Templates.ToolsByKey(), [pause])["t1"]
            .Should().OnlyContain(r => r.CredentialPausedText == null);
    }

    // Spec 061 req 2.2: a row whose light model on another backend is paused says so.
    [Fact]
    public void ResolvedRoutes_MarkARowWhoseLightModelOnAnotherBackendIsPaused_Spec061Req2_2()
    {
        var template = new PipelineJobTemplate { Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r" };
        var profile = AgentRoutingTestData.Profile("p-oc", "opencode", "OpenCode");
        var routing = new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute("p-oc", "commandcode/deepseek/deepseek-v4.1-flash", "auto", LightModel: "inferx/deepseek-v4.1"),
            LightEnabled = true,
        };
        var pause = new AgentCredentialPause(
            "opencode:inferx", CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "", PausedBy: "alice");

        var routes = ResolvedRoutes.For(
            [template], routing, [profile], AgentRoutingTestData.ToolsByKey(("opencode", "opencode")), [pause]);

        routes["t1"].Should().OnlyContain(r =>
            r.CredentialPausedText == "OpenCode · inferx paused — paused by alice, since 2026-11-02 06:26 UTC");
    }

    // Spec 061 DD2: the resolved row names its fallback only while fallback routes are on.
    [Fact]
    public void ResolvedRoutes_ShowTheFallbackLine_OnlyWhenFallbackRoutesAreOn_Spec061DD2()
    {
        var template = new PipelineJobTemplate { Id = "t1", Name = "t", IssueProviderId = "i", RepoProviderId = "r" };
        var on = new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute("p-kiro", "auto", "auto", Fallback: new AgentRoute("p-claude", "claude-haiku-5-5", "low")),
            FallbackEnabled = true,
        };
        var off = on with { FallbackEnabled = false };

        ResolvedRoutes.For([template], on, [Kiro, ClaudeKey], Templates.ToolsByKey())["t1"]
            .Should().OnlyContain(r => r.FallbackText == "Fallback: Claude key · claude-haiku-5-5 · low");
        ResolvedRoutes.For([template], off, [Kiro, ClaudeKey], Templates.ToolsByKey())["t1"]
            .Should().OnlyContain(r => r.FallbackText == null);
    }

    // Spec 061 S10: a paused credential with an available fallback derives no pause text.
    [Fact]
    public async Task Derive_PausedCredential_WithAnAvailableFallback_DerivesNoPauseText_Spec061S10()
    {
        await PauseAsync(AgentCredentials.Kiro);
        var item = Item("dotnet,kiro", AgentCredentials.Kiro) with { FallbackCredential = AgentCredentials.ClaudeApiKey };

        var derived = await PendingHoldTexts.DeriveAsync(
            [item], new PendingHoldSources(Reader(), Pauses()), CancellationToken.None);

        derived[0].HoldText.Should().BeNull();
    }

    // Spec 061 S10: both credentials paused derives the two-pause text.
    [Fact]
    public async Task Derive_PausedCredentialAndFallback_DerivesTheTwoPauseText_Spec061S10()
    {
        await PauseAsync(AgentCredentials.Kiro);
        await PauseAsync(AgentCredentials.ClaudeApiKey);
        var item = Item("dotnet,kiro", AgentCredentials.Kiro) with { FallbackCredential = AgentCredentials.ClaudeApiKey };

        var derived = await PendingHoldTexts.DeriveAsync(
            [item], new PendingHoldSources(Reader(), Pauses()), CancellationToken.None);

        derived[0].HoldText.Should().Be(
            "Kiro paused — quota used up, since 2026-11-02 06:26 UTC; fallback Claude API key paused — quota used up, since 2026-11-02 06:26 UTC");
    }

    [Fact]
    public async Task HoldSetAsync_TellsWhetherTheHoldChanged()
    {
        var id = Guid.NewGuid();
        var runningId = Guid.NewGuid();
        await using (var seed = _db.CreateDbContext())
        {
            seed.WorkItems.Add(new WorkItemEntity
            {
                Id = id,
                Status = WorkItemStatus.Pending,
                TaskType = WorkItemTaskType.Implementation,
                IssueIdentifier = "1",
                IssueProviderConfigId = "ip",
                AgentSelector = "claude",
                CreatedAt = Now,
                TimeoutSeconds = 3600,
            });
            seed.WorkItems.Add(new WorkItemEntity
            {
                Id = runningId,
                Status = WorkItemStatus.Running,
                TaskType = WorkItemTaskType.Implementation,
                IssueIdentifier = "2",
                IssueProviderConfigId = "ip",
                AgentSelector = "claude",
                CreatedAt = Now,
                TimeoutSeconds = 3600,
            });
            await seed.SaveChangesAsync();
        }

        await using (var db = _db.CreateDbContext())
            (await WorkItemHolds.SetAsync(db, id, HoldReasons.ConcurrencyLimit, HoldTexts.AgentsBusy, Now, CancellationToken.None))
                .Should().BeTrue();
        await using (var db = _db.CreateDbContext())
            (await WorkItemHolds.SetAsync(db, id, HoldReasons.ConcurrencyLimit, HoldTexts.AgentsBusy, Now, CancellationToken.None))
                .Should().BeFalse();
        await using (var db = _db.CreateDbContext())
            (await WorkItemHolds.SetAsync(db, id, HoldReasons.CredentialPaused, HoldTexts.AgentsBusy, Now, CancellationToken.None))
                .Should().BeTrue();
        await using (var db = _db.CreateDbContext())
            (await WorkItemHolds.SetAsync(db, Guid.NewGuid(), HoldReasons.ConcurrencyLimit, HoldTexts.AgentsBusy, Now, CancellationToken.None))
                .Should().BeFalse();
        await using (var db = _db.CreateDbContext())
            (await WorkItemHolds.SetAsync(db, runningId, HoldReasons.ConcurrencyLimit, HoldTexts.AgentsBusy, Now, CancellationToken.None))
                .Should().BeFalse();
        await using (var verify = _db.CreateDbContext())
        {
            var running = await verify.WorkItems.SingleAsync(w => w.Id == runningId);
            running.HoldReason.Should().BeNull();
            running.HoldText.Should().BeNull();
        }
        // NOTE [WARNING] No test enters the DbUpdateConcurrencyException catch branch in WorkItemHolds.SetAsync
        // (DispatchRouter.cs:429-433), even though the new <returns> contract explicitly promises false there;
        // deleting the catch or returning true from it would leave this test green. A stale-concurrency-token
        // update case (using a context that still treats RowVersion as a concurrency token) asserting false is needed.
    }

    [Fact]
    public async Task RepeatedLimitHold_AnswersDeferredWithTheSameHold()
    {
        var item = await WorkItemTestData.SeedRoutedPendingAsync(_db);
        var router = AgentRoutingTestSupport.Router(_db);
        var lifecycle = Lifecycle();
        var service = Service(AgentStartGateFakes.Deny(
            new AgentStartDecision(false, LimitScope.Template, LimitSource.Ui, 1, 1)));

        var first = await service.DispatchPendingWorkItemAsync(item.Id, _db, lifecycle, router, CancellationToken.None);
        var second = await service.DispatchPendingWorkItemAsync(item.Id, _db, lifecycle, router, CancellationToken.None);

        (first as Microsoft.AspNetCore.Http.HttpResults.Ok<DispatchPendingResponse>)!.Value!.Reason
            .Should().Be(HoldReasons.ConcurrencyLimit);
        (second as Microsoft.AspNetCore.Http.HttpResults.Ok<DispatchPendingResponse>)!.Value!.Reason
            .Should().Be(HoldReasons.ConcurrencyLimit);
    }

    [Fact]
    public async Task RepeatedPvcHold_AnswersDeferredWithTheSameHold()
    {
        var item = await WorkItemTestData.SeedRoutedPendingAsync(_db);
        var router = AgentRoutingTestSupport.Router(_db);
        var lifecycle = Lifecycle([]);
        var service = Service(AgentStartGateFakes.AllowAll());

        var first = await service.DispatchPendingWorkItemAsync(item.Id, _db, lifecycle, router, CancellationToken.None);
        var second = await service.DispatchPendingWorkItemAsync(item.Id, _db, lifecycle, router, CancellationToken.None);

        (first as Microsoft.AspNetCore.Http.HttpResults.Ok<DispatchPendingResponse>)!.Value!.Reason
            .Should().Be(HoldReasons.PvcUnavailable);
        (second as Microsoft.AspNetCore.Http.HttpResults.Ok<DispatchPendingResponse>)!.Value!.Reason
            .Should().Be(HoldReasons.PvcUnavailable);
    }
}
