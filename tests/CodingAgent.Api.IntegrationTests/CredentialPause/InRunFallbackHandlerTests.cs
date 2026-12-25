using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Spec 061 DD12: an agent that switched a running item to its same-image fallback moves the item and its route, pauses
/// the refused credential, updates the run best effort and never ends the run.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class InRunFallbackHandlerTests
{
    private const string Job = "agent-job-1";
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 6, 26, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Resets = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly AgentProfile ClaudeSub = AgentRoutingTestData.Profile(
        "claude-sub", "dotnet,claude",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.Subscription });
    private static readonly AgentProfile ClaudeKey = AgentRoutingTestData.Profile(
        "claude-key", "dotnet,claude",
        settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey });
    private static readonly AgentProfile OpenCodeMain = AgentRoutingTestData.Profile(
        "profile-oc", "dotnet,opencode", "OpenCode",
        new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = "https://opencode.example" });
    private static readonly AgentProfile OpenCodeFallback = AgentRoutingTestData.Profile(
        "profile-oc-fb", "dotnet,opencode", "OpenCode fallback",
        new Dictionary<string, string> { [ProviderSettingKeys.BaseUrl] = "https://opencode.example" });

    private static readonly AgentRouteSnapshot ClaudeRoute = new(
        "claude-sub", "claude-sub", JobTemplateProviderType.Claude, "sonnet", "high",
        AgentRouteSource.GlobalDefault,
        InRunFallback: new AgentRouteSnapshot(
            "claude-key", "claude-key", JobTemplateProviderType.Claude, "claude-haiku-5-5", "low",
            AgentRouteSource.GlobalDefault));

    private readonly AgentRoutingTestSupport.InMemoryFactory _db = new(Guid.NewGuid().ToString());
    private readonly SettableTime _time = new(Now);
    private readonly Mock<IAgentProfileStore> _profiles = new();
    private readonly Mock<IOrchestratorRunService> _runs = new();
    private readonly Mock<IRunLifecycleManager> _lifecycle = new();
    private readonly CredentialPauseStore _pauses;
    private readonly WorkItemTransitionService _transitions;

    public InRunFallbackHandlerTests()
    {
        _pauses = new CredentialPauseStore(_db, new AgentRoutingTestSupport.SemaphoreLockProvider(), _time, Serilog.Core.Logger.None);
        _transitions = new WorkItemTransitionService(_db, NullLogger<WorkItemTransitionService>.Instance);
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClaudeSub, ClaudeKey]);
    }

    private InRunFallbackHandler Handler(Serilog.ILogger? logger = null) =>
        new(_db, _pauses, _profiles.Object, _runs.Object, _time, logger ?? Serilog.Core.Logger.None);

    private ProviderFailureHandler FailureHandler() =>
        new(_db, _transitions, _pauses, _lifecycle.Object, new WorkItemStore(_db, _runs.Object, Connections.JobConnectionCheckTests.AllowsAll(), Connections.JobConnectionCheckTests.FreeLock()), _profiles.Object, _time,
            Serilog.Core.Logger.None);

    private static CredentialFallbackReport Report(string? model = "sonnet", string? category = null, string step = "codegen") =>
        new(AgentProviderFailure.Create(category ?? AgentProviderFailure.QuotaExhausted, Resets, "usage limit") with { Model = model },
            step, Now.AddMinutes(-5));

    private static AgentRouteSnapshot OpenCodeRoute(string model, string? lightModel = null) => new(
        "profile-oc", "OpenCode", JobTemplateProviderType.Opencode, model, "auto",
        AgentRouteSource.GlobalDefault,
        lightModel,
        InRunFallback: new AgentRouteSnapshot(
            "profile-oc-fb", "OpenCode fallback", JobTemplateProviderType.Opencode, "zen/free-model", "auto",
            AgentRouteSource.GlobalDefault));

    private static void PinRoute(WorkItemEntity entity, AgentRouteSnapshot? route, string? profileId, string selector)
    {
        var request = JsonSerializer.Deserialize<JobDistributionRequest>(entity.Payload!, PipelineJsonOptions.Lenient)! with
        {
            AgentSelector = selector,
            ResolvedProfileId = profileId,
            Route = route,
        };
        entity.Payload = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
    }

    private Task<WorkItemEntity> SeedClaudeRunningAsync(
        WorkItemStatus status = WorkItemStatus.Running, AgentRouteSnapshot? route = null,
        Action<WorkItemEntity>? configure = null) =>
        WorkItemTestData.SeedRoutedPendingAsync(_db, e =>
        {
            e.Status = status;
            e.K8sJobName = Job;
            e.AssignedAgentId = Job;
            e.Credential = AgentCredentials.ClaudeSubscription;
            e.FallbackCredential = AgentCredentials.ClaudeApiKey;
            e.AgentSelector = "dotnet,claude";
            PinRoute(e, route ?? ClaudeRoute, (route ?? ClaudeRoute).ProfileId, "dotnet,claude");
            configure?.Invoke(e);
        });

    private Task<WorkItemEntity> SeedOpenCodeRunningAsync(AgentRouteSnapshot route) =>
        WorkItemTestData.SeedRoutedPendingAsync(_db, e =>
        {
            e.Status = WorkItemStatus.Running;
            e.K8sJobName = Job;
            e.AssignedAgentId = Job;
            e.Credential = "opencode:commandcode";
            e.FallbackCredential = "opencode:zen";
            e.AgentSelector = "dotnet,opencode";
            PinRoute(e, route, route.ProfileId, "dotnet,opencode");
        });

    private async Task<List<WorkItemEntity>> AllAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.WorkItems.AsNoTracking().ToListAsync();
    }

    private static JobDistributionRequest ReadPayload(WorkItemEntity item) =>
        JsonSerializer.Deserialize<JobDistributionRequest>(item.Payload!, PipelineJsonOptions.Lenient)!;

    [Fact]
    public async Task Switch_FromTheRunningAgent_PausesTheMainCredential_MovesTheItemAndItsRoute_AndKeepsItRunning_Spec061Req4_2()
    {
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var items = await AllAsync();
        items.Should().ContainSingle();
        var stored = items.Single();
        stored.Status.Should().Be(WorkItemStatus.Running);
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeSubscription);

        var pause = await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None);
        pause.Should().NotBeNull();
        pause!.Source.Should().Be(CredentialPauseSources.Auto);
        pause.Reason.Should().Be(CredentialPauseReasons.QuotaExhausted);
        pause.Until.Should().Be(Resets);
        pause.WorkItemId.Should().Be(item.Id);

        var payload = ReadPayload(stored);
        payload.ResolvedProfileId.Should().Be("claude-key");
        payload.Route.Should().NotBeNull();
        payload.Route!.ProfileId.Should().Be("claude-key");
        payload.Route.IsFallback.Should().BeTrue();
        payload.Route.FallbackReason.Should().Be(CredentialPauseReasons.QuotaExhausted);
        payload.Route.FallbackFrom.Should().Be(AgentCredentials.ClaudeSubscription);
        payload.Route.SwitchedAtStep.Should().Be("codegen");
        payload.Route.SwitchedAt.Should().Be(Now);
        payload.Route.InRunFallback.Should().BeNull();
    }

    [Fact]
    public async Task Switch_UnknownStep_NormalizesTheStepToOther()
    {
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(step: "not_a_phase"), CancellationToken.None);

        switched.Should().BeTrue();
        ReadPayload((await AllAsync()).Single()).Route!.SwitchedAtStep.Should().Be("other");
    }

    [Fact]
    public async Task Switch_WhenThePauseCannotBeStored_StillSwitches_AndKeepsTheRun()
    {
        var item = await SeedClaudeRunningAsync();
        var lockFails = new Mock<CodingAgent.Infrastructure.Locking.IDistributedLockProvider>();
        lockFails.Setup(l => l.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("advisory lock timed out"));
        var pauses = new CredentialPauseStore(_db, lockFails.Object, _time, Serilog.Core.Logger.None);
        var handler = new InRunFallbackHandler(_db, pauses, _profiles.Object, _runs.Object, _time, Serilog.Core.Logger.None);

        var switched = await handler.SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var stored = (await AllAsync()).Single();
        stored.Status.Should().Be(WorkItemStatus.Running);
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        ReadPayload(stored).Route!.IsFallback.Should().BeTrue();
    }

    [Fact]
    public async Task Switch_FromAnotherReporter_ChangesNothing_Spec061S3()
    {
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, "someone-else", Report(), CancellationToken.None);

        switched.Should().BeFalse();
        var stored = (await AllAsync()).Single();
        stored.Status.Should().Be(WorkItemStatus.Running);
        stored.Credential.Should().Be(AgentCredentials.ClaudeSubscription);
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(WorkItemStatus.Pending)]
    [InlineData(WorkItemStatus.Failed)]
    [InlineData(WorkItemStatus.Succeeded)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task Switch_ItemNotRunning_ChangesNothing_Spec061S3(WorkItemStatus status)
    {
        var item = await SeedClaudeRunningAsync(status);

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeFalse();
        (await AllAsync()).Single().Status.Should().Be(status);
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_ItemWithoutAnInRunFallback_ChangesNothing_Spec061S3()
    {
        var item = await SeedClaudeRunningAsync(route: ClaudeRoute with { InRunFallback = null });

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeFalse();
        (await AllAsync()).Single().Credential.Should().Be(AgentCredentials.ClaudeSubscription);
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_ReportedTwice_TheSecondChangesNothing_Spec061R5()
    {
        var item = await SeedClaudeRunningAsync();
        var handler = Handler();

        var first = await handler.SwitchAsync(item.Id, Job, Report(), CancellationToken.None);
        var second = await handler.SwitchAsync(item.Id, Job, Report(model: "claude-haiku-5-5"), CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse();
        (await AllAsync()).Single().Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        var pause = await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None);
        pause.Should().NotBeNull();
        pause!.Detail.Should().Be("usage limit");
    }

    [Fact]
    public async Task Switch_AModelOfNoneOfTheRoutesCredentials_PausesTheItemsCredential_Spec061S3()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([OpenCodeMain, OpenCodeFallback]);
        var item = await SeedOpenCodeRunningAsync(OpenCodeRoute("commandcode/deepseek/x"));

        var switched = await Handler().SwitchAsync(item.Id, Job, Report("other/x"), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:other", CancellationToken.None)).Should().BeNull();
        var stored = (await AllAsync()).Single();
        ReadPayload(stored).Route!.FallbackFrom.Should().Be("opencode:commandcode");
    }

    [Fact]
    public async Task Switch_TheLightModelsBackendRefused_PausesThatBackend_Spec061B1()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([OpenCodeMain, OpenCodeFallback]);
        var item = await SeedOpenCodeRunningAsync(OpenCodeRoute("commandcode/deepseek/x", "cheap/light-x"));

        var switched = await Handler().SwitchAsync(item.Id, Job, Report("cheap/light-x"), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:cheap", CancellationToken.None)).Should().NotBeNull();
        var stored = (await AllAsync()).Single();
        ReadPayload(stored).Route!.FallbackFrom.Should().Be("opencode:cheap");
    }

    [Fact]
    public async Task Switch_AfterTheMainProfileMovedToTheApiKey_PausesTheCredentialTheRunUsed()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClaudeSub with { Settings = ClaudeKey.Settings }, ClaudeKey]);
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeApiKey, CancellationToken.None)).Should().BeNull();
        var stored = (await AllAsync()).Single();
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeSubscription);
        ReadPayload(stored).Route!.FallbackFrom.Should().Be(AgentCredentials.ClaudeSubscription);
    }

    [Fact]
    public async Task Switch_AfterTheFallbackProfileChangedItsAuthMode_KeepsTheCredentialStoredAtDispatch()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClaudeSub, ClaudeKey with { Settings = ClaudeSub.Settings }]);
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var stored = (await AllAsync()).Single();
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeSubscription);
    }

    [Fact]
    public async Task Switch_ItemHasNoFallbackCredential_TakesTheFallbackProfiles()
    {
        var item = await SeedClaudeRunningAsync(configure: e => e.FallbackCredential = null);

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var stored = (await AllAsync()).Single();
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeSubscription);
    }

    [Fact]
    public async Task Switch_OpenCodeMainProfileIsMissing_PausesTheItemsCredential()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([OpenCodeFallback]);
        var item = await SeedOpenCodeRunningAsync(OpenCodeRoute("commandcode/deepseek/x", "cheap/light-x"));

        var switched = await Handler().SwitchAsync(item.Id, Job, Report("cheap/light-x"), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:cheap", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_UpdatesTheLiveRunsModel_Spec061DD12()
    {
        var item = await SeedClaudeRunningAsync();
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = item.Id.ToString(),
            IssueIdentifier = new IssueIdentifier(item.IssueIdentifier),
            IssueTitle = "t",
            IssueProviderConfigId = "issue-provider",
            RepoProviderConfigId = "repo-provider",
            RunType = PipelineRunType.Implementation,
            InitiatedBy = "test",
        });
        _runs.Setup(r => r.GetRun(new RunId(item.Id.ToString()))).Returns(run);

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        _runs.Verify(r => r.ReplaceRun(It.Is<PipelineRun>(p => p.ModelName == "claude-haiku-5-5")), Times.Once);
    }

    [Fact]
    public async Task Switch_WhenTheRunCannotBeUpdated_StillReturnsTrue_Spec061B4()
    {
        var item = await SeedClaudeRunningAsync();
        _runs.Setup(r => r.GetRun(new RunId(item.Id.ToString()))).Throws(new InvalidOperationException("run store down"));

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        (await AllAsync()).Single().Credential.Should().Be(AgentCredentials.ClaudeApiKey);
    }

    [Fact]
    public async Task Switch_RecordsTheInRunFallbackCounter_Spec061Req7_1()
    {
        var item = await SeedClaudeRunningAsync();
        var measurements = new List<(long Value, Dictionary<string, string> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.SourceName && instrument.Name == "pipeline.routing.fallbacks")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? "");
            if (map.GetValueOrDefault("stage") == PipelineTelemetry.RouteFallbackStages.InRun
                && map.GetValueOrDefault("to_credential") == AgentCredentials.ClaudeApiKey)
                measurements.Add((value, map));
        });
        listener.Start();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        measurements.Should().ContainSingle();
        var measurement = measurements.Single();
        measurement.Value.Should().Be(1);
        measurement.Tags.Should().Contain(new Dictionary<string, string>
        {
            ["task_type"] = nameof(WorkItemTaskType.Implementation),
            ["stage"] = PipelineTelemetry.RouteFallbackStages.InRun,
            ["reason"] = CredentialPauseReasons.QuotaExhausted,
            ["from_credential"] = AgentCredentials.ClaudeSubscription,
            ["to_credential"] = AgentCredentials.ClaudeApiKey,
        });
    }

    [Fact]
    public async Task Switch_ThenTheFallbackIsRefusedToo_TheFailurePausesTheFallbacksCredential_Spec061R1()
    {
        var item = await SeedClaudeRunningAsync();
        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var handled = await FailureHandler().HandleAsync(
            item.Id, Job, Report("claude-haiku-5-5").Failure, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeApiKey, CancellationToken.None)).Should().NotBeNull();
        var items = await AllAsync();
        items.Single(w => w.Id == item.Id).Status.Should().Be(WorkItemStatus.Failed);
        items.Single(w => w.Id != item.Id).Credential.Should().Be(AgentCredentials.ClaudeApiKey);
    }

    // ── Additional branch coverage for the Sonar new-code gate ───────────────

    [Fact]
    public async Task Switch_MissingItem_ChangesNothing()
    {
        var switched = await Handler().SwitchAsync(Guid.NewGuid(), Job, Report(), CancellationToken.None);

        switched.Should().BeFalse();
        (await AllAsync()).Should().BeEmpty();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_UnreadablePayload_ChangesNothing()
    {
        var item = await SeedClaudeRunningAsync(configure: e => e.Payload = "{not-json");

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeFalse();
        (await AllAsync()).Single().Credential.Should().Be(AgentCredentials.ClaudeSubscription);
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_RouteIsNull_ChangesNothing()
    {
        var item = await SeedClaudeRunningAsync(configure: e => PinRoute(e, null, null, "dotnet,claude"));

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeFalse();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_ModelIsBlank_PausesTheItemsCredential_Spec061S3()
    {
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(model: null), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Switch_MainProfileIsMissing_PausesTheItemsCredential()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClaudeKey]);
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Switch_FallbackProfileIsGone_SwitchesTheRoute_AndKeepsTheCredential()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([ClaudeSub]);
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        var stored = (await AllAsync()).Single();
        stored.Credential.Should().Be(AgentCredentials.ClaudeSubscription);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        ReadPayload(stored).ResolvedProfileId.Should().Be("claude-key");
    }

    [Fact]
    public async Task Switch_ItemHasNoCredential_PausesNothing()
    {
        var item = await SeedClaudeRunningAsync(configure: e => e.Credential = null);

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(model: null), CancellationToken.None);

        switched.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Switch_DispatchedItem_IsAccepted_Spec061Req4_2()
    {
        var item = await SeedClaudeRunningAsync(WorkItemStatus.Dispatched);

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
        (await AllAsync()).Single().Status.Should().Be(WorkItemStatus.Dispatched);
    }

    [Fact]
    public async Task Switch_OnlyTheK8sJobNameMatches_IsAccepted()
    {
        var item = await SeedClaudeRunningAsync(configure: e => e.AssignedAgentId = "another-agent");

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
    }

    [Fact]
    public async Task Switch_OnlyTheAssignedAgentIdMatches_IsAccepted()
    {
        var item = await SeedClaudeRunningAsync(configure: e => e.K8sJobName = "another-job");

        var switched = await Handler().SwitchAsync(item.Id, Job, Report(), CancellationToken.None);

        switched.Should().BeTrue();
    }

    [Fact]
    public async Task Switch_WithAnAuthFailure_PausesWithTheAuthReason()
    {
        var item = await SeedClaudeRunningAsync();

        var switched = await Handler().SwitchAsync(
            item.Id, Job,
            new CredentialFallbackReport(
                AgentProviderFailure.Create(AgentProviderFailure.AuthFailed, null, "401 invalid api key") with
                {
                    Model = "sonnet",
                },
                "codegen", Now),
            CancellationToken.None);

        switched.Should().BeTrue();
        var pause = await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None);
        pause.Should().NotBeNull();
        pause!.Reason.Should().Be(CredentialPauseReasons.AuthFailed);
        pause.Until.Should().BeNull();
    }
}
