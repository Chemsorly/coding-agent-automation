using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Moq;
using Serilog.Events;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Spec 061 req 3.1–3.3, 7.1, 7.2, DD4, R6: dispatch routes an item whose main credential is paused to its row's
/// fallback while that route's credential is available.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class FallbackDispatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 6, 26, 0, TimeSpan.Zero);
    private readonly AgentRoutingTestSupport.InMemoryFactory _db = new(Guid.NewGuid().ToString());
    private readonly SettableTime _time = new(Now);
    private readonly List<LogEvent> _events = [];

    private static readonly AgentProfile Kiro = AgentRoutingTestData.Profile("profile-kiro", "dotnet,kiro", "Kiro");
    private static readonly AgentProfile ClaudeKey = AgentRoutingTestData.Profile(
        "profile-claude-key", "claude", "Claude key",
        new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey });
    private static readonly JobTemplateStore Templates = AgentRoutingTestData.JobTemplates(
        ("dotnet,kiro", JobTemplateProviderType.Kiro), ("claude", JobTemplateProviderType.Claude));

    private DispatchRouter Router(
        IReadOnlyList<AgentProfile>? profiles = null,
        JobTemplateStore? jobTemplates = null) =>
        AgentRoutingTestSupport.Router(
            _db,
            profiles: profiles ?? [Kiro, ClaudeKey],
            jobTemplates: jobTemplates ?? Templates,
            time: _time,
            logger: AgentRoutingTestSupport.Logger(_events));

    private CredentialPauseStore Pauses() =>
        new(_db, new AgentRoutingTestSupport.SemaphoreLockProvider(), _time, Serilog.Core.Logger.None);

    private static Pipeline.Models.AgentRouting FallbackTable(bool fallbackEnabled = true) => new()
    {
        Default = new AgentRoute("profile-kiro", "auto", "auto",
            Fallback: new AgentRoute("profile-claude-key", "claude-haiku-5-5", "auto")),
        FallbackEnabled = fallbackEnabled,
    };

    private static Pipeline.Models.AgentRouting MainOnlyTable() => new()
    {
        Default = new AgentRoute("profile-kiro", "auto", "auto"),
    };

    private static AgentCredentialPause KiroQuotaPause() => new(
        AgentCredentials.Kiro, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto, Now, null, "quota");

    private static AgentCredentialPause ApiKeyManualPause() => new(
        AgentCredentials.ClaudeApiKey, CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "",
        PausedBy: "alice");

    private Task<WorkItemEntity> SeedAsync(Pipeline.Models.AgentRouting routing) =>
        WorkItemTestData.SeedRoutedPendingAsync(_db, routing: routing);

    private async Task<WorkItemEntity> ReadAsync(Guid id)
    {
        await using var db = _db.CreateDbContext();
        return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
    }

    private static JobDistributionRequest Payload(WorkItemEntity entity) =>
        JsonSerializer.Deserialize<JobDistributionRequest>(entity.Payload!, PipelineJsonOptions.Lenient)!;

    [Fact]
    public async Task MainAvailable_RoutesOnMain_AndPinsTheFallbackCredential_Spec061Req3_3()
    {
        var item = await SeedAsync(FallbackTable());

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        outcome.Credential.Should().Be(AgentCredentials.Kiro);
        outcome.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        var stored = await ReadAsync(item.Id);
        stored.Credential.Should().Be(AgentCredentials.Kiro);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.AgentSelector.Should().Be("dotnet,kiro");
        Payload(stored).Route!.IsFallback.Should().BeFalse();
    }

    [Fact]
    public async Task MainPaused_NoFallback_IsHeldAsToday_Spec061Req3_2()
    {
        var item = await SeedAsync(MainOnlyTable());
        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Held);
        outcome.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        outcome.HoldText.Should().StartWith("Kiro paused — quota used up");
        outcome.FallbackCredential.Should().BeNull();
        var stored = await ReadAsync(item.Id);
        stored.FallbackCredential.Should().BeNull();
    }

    [Fact]
    public async Task MainPaused_FallbackAvailable_RoutesToTheFallback_Spec061Req3_1()
    {
        var item = await SeedAsync(FallbackTable());
        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        outcome.TemplateKey.Should().Be("claude");
        outcome.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        outcome.FallbackCredential.Should().Be(AgentCredentials.Kiro);
        var stored = await ReadAsync(item.Id);
        stored.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        stored.FallbackCredential.Should().Be(AgentCredentials.Kiro);
        stored.AgentSelector.Should().Be("claude");
        stored.HoldReason.Should().BeNull();
        var payload = Payload(stored);
        payload.ResolvedProfileId.Should().Be("profile-claude-key");
        payload.Route!.ProfileId.Should().Be("profile-claude-key");
        payload.Route!.Model.Should().Be("claude-haiku-5-5");
        payload.Route!.IsFallback.Should().BeTrue();
        payload.Route!.FallbackReason.Should().Be(CredentialPauseReasons.QuotaExhausted);
        payload.Route!.FallbackFrom.Should().Be(AgentCredentials.Kiro);
        var log = _events.Should().ContainSingle(e =>
            e.Level == LogEventLevel.Information
            && e.MessageTemplate.Text.StartsWith("Routed {TaskType} work item {WorkItemId} to fallback", StringComparison.Ordinal)).Which;
        log.Properties["FallbackStage"].ToString().Should().Be("\"dispatch\"");
        log.Properties["FallbackFrom"].ToString().Should().Be("\"kiro\"");
        log.Properties["FallbackTo"].ToString().Should().Be("\"claude-api-key\"");
        log.Properties["FallbackReason"].ToString().Should().Be("\"quota_exhausted\"");
    }

    [Fact]
    public async Task MainAndFallbackPaused_IsHeldWithTheTwoPauseText_Spec061Req3_2()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause(), CancellationToken.None);
        await pauses.PauseAsync(ApiKeyManualPause(), CancellationToken.None);

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Held);
        outcome.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        outcome.HoldText.Should().Be(
            "Kiro paused — quota used up, since 2026-11-02 06:26 UTC; fallback Claude API key paused — paused by alice, since 2026-11-02 06:26 UTC");
        outcome.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        var stored = await ReadAsync(item.Id);
        stored.Credential.Should().Be(AgentCredentials.Kiro);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
    }

    [Fact]
    public async Task MainResumed_NextDispatchIsBackOnMain_Spec061Req3_3()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause(), CancellationToken.None);
        var router = Router();
        (await router.RouteAsync(item.Id, CancellationToken.None)).Status.Should().Be(DispatchRouteStatus.Routed);

        await pauses.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None);
        var outcome = await router.RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        var stored = await ReadAsync(item.Id);
        stored.Credential.Should().Be(AgentCredentials.Kiro);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        var payload = Payload(stored);
        payload.Route!.ProfileId.Should().Be("profile-kiro");
        payload.Route!.IsFallback.Should().BeFalse();
    }

    [Fact]
    public async Task AFallbackPinnedItem_WhoseFallbackIsPausedButMainIsAvailable_IsNotHeld_AndReturnsToMain_Spec061Req3_3()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause(), CancellationToken.None);
        var router = Router();
        (await router.RouteAsync(item.Id, CancellationToken.None)).Status.Should().Be(DispatchRouteStatus.Routed);
        var pinned = await ReadAsync(item.Id);
        pinned.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        pinned.FallbackCredential.Should().Be(AgentCredentials.Kiro);

        await pauses.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None);
        await pauses.PauseAsync(ApiKeyManualPause(), CancellationToken.None);
        (await ReadAsync(item.Id)).HoldReason.Should().BeNull();

        var outcome = await router.RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        var stored = await ReadAsync(item.Id);
        stored.Credential.Should().Be(AgentCredentials.Kiro);
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        Payload(stored).Route!.IsFallback.Should().BeFalse();
    }

    [Fact]
    public async Task ALightModelOnAPausedOpenCodeBackend_CountsAsMainPaused_Spec061Req2_2()
    {
        var openCode = AgentRoutingTestData.Profile("profile-oc", "opencode", "OpenCode");
        var item = await SeedAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute("profile-oc", "commandcode/deepseek/deepseek-v4.1-flash", "auto",
                LightModel: "inferx/deepseek-v4.1", Fallback: new AgentRoute("profile-kiro", "auto", "auto")),
            FallbackEnabled = true,
            LightEnabled = true,
        });
        await Pauses().PauseAsync(new AgentCredentialPause(
            "opencode:inferx", CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "",
            PausedBy: "alice"), CancellationToken.None);

        var outcome = await Router(
            profiles: [openCode, Kiro],
            jobTemplates: AgentRoutingTestData.JobTemplates(
                ("opencode", JobTemplateProviderType.Opencode), ("dotnet,kiro", JobTemplateProviderType.Kiro)))
            .RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        outcome.Credential.Should().Be(AgentCredentials.Kiro);
    }

    [Fact]
    public async Task FallbackRoutesOff_IgnoresTheFallback_Spec061R6()
    {
        var item = await SeedAsync(FallbackTable(fallbackEnabled: false));
        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Held);
        outcome.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        outcome.HoldText.Should().StartWith("Kiro paused — quota used up");
        outcome.HoldText.Should().NotContain("; fallback ");
        outcome.FallbackCredential.Should().BeNull();
        var stored = await ReadAsync(item.Id);
        stored.FallbackCredential.Should().BeNull();
    }

    [Fact]
    public async Task FallbackTemplateMissing_IsHeldNoTemplate_OnTheFallback_Spec061Req3_1()
    {
        var fallbackProfile = AgentRoutingTestData.Profile("profile-oc", "java,opencode");
        var item = await SeedAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute("profile-kiro", "auto", "auto",
                Fallback: new AgentRoute("profile-oc", "auto", "auto")),
            FallbackEnabled = true,
        });
        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        var outcome = await Router(profiles: [Kiro, fallbackProfile]).RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Held);
        outcome.HoldReason.Should().Be(HoldReasons.NoTemplate);
        outcome.HoldText.Should().Be(
            "Job template java,opencode of agent profile 'profile-oc' does not exist in the Helm values");
        outcome.TemplateKey.Should().Be("java,opencode");
        outcome.FallbackCredential.Should().Be(AgentCredentials.Kiro);
        var stored = await ReadAsync(item.Id);
        stored.AgentSelector.Should().Be("java,opencode");
        stored.Credential.Should().BeNull();
        stored.FallbackCredential.Should().Be(AgentCredentials.Kiro);
        var payload = Payload(stored);
        payload.Route!.ProfileId.Should().Be("profile-oc");
        payload.Route!.IsFallback.Should().BeTrue();
        payload.Route!.FallbackReason.Should().Be(CredentialPauseReasons.QuotaExhausted);
        payload.Route!.FallbackFrom.Should().Be(AgentCredentials.Kiro);
    }

    // Spec 056 order: a missing main template holds the item as no_template before any pause is checked, so the
    // fallback is not used even while the main credential is paused.
    [Fact]
    public async Task MainTemplateMissing_WhileMainPaused_WithUsableFallback_IsHeldNoTemplate_OnMain()
    {
        var item = await SeedAsync(FallbackTable());
        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        var outcome = await Router(
            jobTemplates: AgentRoutingTestData.JobTemplates(("claude", JobTemplateProviderType.Claude)))
            .RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Held);
        outcome.HoldReason.Should().Be(HoldReasons.NoTemplate);
        outcome.HoldText.Should().Be(
            "Job template dotnet,kiro of agent profile 'Kiro' does not exist in the Helm values");
        outcome.TemplateKey.Should().Be("dotnet,kiro");
        outcome.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        var stored = await ReadAsync(item.Id);
        stored.AgentSelector.Should().Be("dotnet,kiro");
        stored.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        var payload = Payload(stored);
        payload.Route!.ProfileId.Should().Be("profile-kiro");
        payload.Route!.IsFallback.Should().BeFalse();
    }

    [Fact]
    public async Task FallbackProfileMissing_LogsAtDebug_AndUsesTheMainRoute_Spec061DD4()
    {
        var item = await SeedAsync(new Pipeline.Models.AgentRouting
        {
            Default = new AgentRoute("profile-kiro", "auto", "auto",
                Fallback: new AgentRoute("profile-gone", "auto", "auto")),
            FallbackEnabled = true,
        });

        var outcome = await Router().RouteAsync(item.Id, CancellationToken.None);

        outcome.Status.Should().Be(DispatchRouteStatus.Routed);
        outcome.TemplateKey.Should().Be("dotnet,kiro");
        outcome.Credential.Should().Be(AgentCredentials.Kiro);
        outcome.FallbackCredential.Should().BeNull();
        var debug = _events.Should().ContainSingle(e => e.Level == LogEventLevel.Debug).Which;
        debug.MessageTemplate.Text.Should()
            .Be("Fallback of {TaskType} work item {WorkItemId} cannot be used: {FallbackProblem}");
    }

    [Fact]
    public async Task Preview_IsFallbackAware_AndWritesNothing_Spec061Req3_1()
    {
        var item = await SeedAsync(FallbackTable());
        var request = Payload(item);
        var pauses = Pauses();
        var router = Router();
        await pauses.PauseAsync(KiroQuotaPause(), CancellationToken.None);

        (await router.PreviewAsync(request, CancellationToken.None)).Should().BeNull();
        await pauses.PauseAsync(ApiKeyManualPause(), CancellationToken.None);
        (await router.PreviewAsync(request, CancellationToken.None)).Should().Be(
            "Kiro paused — quota used up, since 2026-11-02 06:26 UTC; fallback Claude API key paused — paused by alice, since 2026-11-02 06:26 UTC");
        (await ReadAsync(item.Id)).AgentSelector.Should().BeEmpty();
        _events.Should().NotContain(e => e.MessageTemplate.Text.StartsWith("Routed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AResume_EmptiesTheStoredJobTemplate_OfAnItemOnItsFallback()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause(), CancellationToken.None);
        var router = Router();
        await router.RouteAsync(item.Id, CancellationToken.None);
        (await ReadAsync(item.Id)).AgentSelector.Should().Be("claude");

        await pauses.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None);

        var resumed = await ReadAsync(item.Id);
        resumed.AgentSelector.Should().BeEmpty();
        resumed.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        await router.RouteAsync(item.Id, CancellationToken.None);
        (await ReadAsync(item.Id)).AgentSelector.Should().Be("dotnet,kiro");
    }

    [Fact]
    public async Task APause_EmptiesTheStoredJobTemplate_OnlyOfQueuedItemsThatMayMove()
    {
        var moves = await SeedAsync(FallbackTable());
        await Router().RouteAsync(moves.Id, CancellationToken.None);
        (await ReadAsync(moves.Id)).AgentSelector.Should().Be("dotnet,kiro");
        var noFallback = await SeedStoredOnKiroAsync();
        var starting = await SeedStoredOnKiroAsync(e =>
        {
            e.FallbackCredential = AgentCredentials.ClaudeApiKey;
            e.K8sJobName = "caa-1";
        });
        var running = await SeedStoredOnKiroAsync(e =>
        {
            e.FallbackCredential = AgentCredentials.ClaudeApiKey;
            e.Status = WorkItemStatus.Running;
        });

        await Pauses().PauseAsync(KiroQuotaPause(), CancellationToken.None);

        (await ReadAsync(moves.Id)).AgentSelector.Should().BeEmpty();
        (await ReadAsync(noFallback.Id)).AgentSelector.Should().Be("dotnet,kiro");
        (await ReadAsync(starting.Id)).AgentSelector.Should().Be("dotnet,kiro");
        (await ReadAsync(running.Id)).AgentSelector.Should().Be("dotnet,kiro");
    }

    [Fact]
    public async Task APauseThatEndsByItself_EmptiesTheStoredJobTemplate()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause() with { Until = Now.AddHours(1) }, CancellationToken.None);
        await Router().RouteAsync(item.Id, CancellationToken.None);
        (await ReadAsync(item.Id)).AgentSelector.Should().Be("claude");

        _time.Now = Now.AddHours(2);
        (await pauses.LoadAllAsync(CancellationToken.None)).Should().BeEmpty();

        (await ReadAsync(item.Id)).AgentSelector.Should().BeEmpty();
    }

    [Fact]
    public async Task AnExtendedPause_KeepsTheStoredJobTemplate()
    {
        var item = await SeedAsync(FallbackTable());
        var pauses = Pauses();
        await pauses.PauseAsync(KiroQuotaPause() with { Until = Now.AddHours(1) }, CancellationToken.None);
        await Router().RouteAsync(item.Id, CancellationToken.None);

        var extended = await pauses.PauseAsync(KiroQuotaPause() with { Until = Now.AddHours(5) }, CancellationToken.None);

        extended!.Until.Should().Be(Now.AddHours(5));
        (await ReadAsync(item.Id)).AgentSelector.Should().Be("claude");
    }

    /// <summary>A Pending item whose last route stored Kiro's job template and credential.</summary>
    private Task<WorkItemEntity> SeedStoredOnKiroAsync(Action<WorkItemEntity>? configure = null) =>
        WorkItemTestData.SeedRoutedPendingAsync(_db, e =>
        {
            e.AgentSelector = "dotnet,kiro";
            e.Credential = AgentCredentials.Kiro;
            configure?.Invoke(e);
        }, FallbackTable());
}
