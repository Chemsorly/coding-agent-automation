using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Scheduler.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Unit tests for <see cref="OrphanedLabelRecoveryService"/> — dual-label detection and resolution.
///
/// Tests call the internal <see cref="OrphanedLabelRecoveryService.SweepOnceForTestAsync"/> method
/// directly to avoid BackgroundService timer races and thread-scheduling flakiness.
///
/// Each sweep invocation creates four <see cref="IIssueProvider"/> instances:
/// <list type="bullet">
///   <item>Pass 1: queries agent:state:in-progress issues.</item>
///   <item>Pass 2: queries agent:state:done issues.</item>
///   <item>Pass 3: queries agent:state:error issues.</item>
///   <item>Pass 4: queries agent:state:needs-refinement issues.</item>
/// </list>
/// Helper methods name the provider instances explicitly to prevent cross-contamination.
///
/// Covers the new dual-label sweep introduced for issue #2648:
/// <list type="bullet">
///   <item>Pass 1 (agent:state:in-progress scan) — dual-label route via TryRecoverSingleIssueAsync.</item>
///   <item>Pass 2 (agent:state:done scan) — ScanProviderForDualLabelIssuesAsync.</item>
///   <item>Pass 3 (agent:state:error scan) — ScanProviderForDualLabelIssuesAsync.</item>
///   <item>Pass 4 (agent:state:needs-refinement scan) — ScanProviderForDualLabelIssuesAsync.</item>
///   <item>Precedence resolution, idempotency, Defense 3 guard, agent:generated coexistence.</item>
/// </list>
/// </summary>
[Collection("Metrics")]
public sealed class OrphanedLabelRecoveryServiceTests : IDisposable
{
    private readonly Mock<IOrchestratorRunService> _mockRunService = new();
    private readonly Mock<IPipelineApiConfigClient> _mockConfigClient = new();
    private readonly Mock<IPipelineApiWorkItemClient> _mockWorkItemClient = new();
    private readonly Mock<IProviderFactory> _mockProviderFactory = new(MockBehavior.Strict);
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<ILogger> _mockLogger = new();

    private static readonly string[] InProgressLabels = ["agent:state:in-progress"];
    private readonly CancellationTokenSource _cts = new();

    public OrphanedLabelRecoveryServiceTests()
    {
        _mockLogger
            .Setup(l => l.ForContext<OrphanedLabelRecoveryService>())
            .Returns(_mockLogger.Object);
        _mockLogger
            .Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>()))
            .Returns(_mockLogger.Object);

        // Default: single template pointing at provider-1.
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" }
            });

        // Default: no project has an epic tracker.
        _mockConfigClient
            .Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());

        // Default: provider-1 config exists.
        _mockConfigClient
            .Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new()
                {
                    Id = "provider-1", Kind = ProviderKind.Issue,
                    DisplayName = "Provider 1", ProviderType = "GitHub",
                    Settings = new Dictionary<string, string>()
                }
            });

        // Default: no active WorkItems — issues are not distributed.
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Default: no recently-completed runs.
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()))
            .Returns(false);

        // Default: issue is not being processed in-memory.
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()))
            .Returns(false);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    /// <summary>
    /// Builds an <see cref="IServiceScopeFactory"/> backed by a minimal ServiceCollection that
    /// returns the test mocks when the API client types are resolved inside a scope.
    /// Using <c>AddSingleton(instance)</c> means every scope resolution returns the same mock
    /// object, keeping <c>Mock.Verify()</c> assertions working correctly.
    /// </summary>
    /// <remarks>
    /// TODO [WARNING]: Singleton registration means a cached-scope regression would not be detected.
    /// See the same TODO in <c>LoopWatchdogServiceTests.CreateScopeFactory</c> for details.
    /// </remarks>
    private IServiceScopeFactory CreateScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_mockConfigClient.Object);
        services.AddSingleton(_mockWorkItemClient.Object);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private OrphanedLabelRecoveryService CreateService() => new(
        _mockRunService.Object,
        CreateScopeFactory(),
        _mockProviderFactory.Object,
        _mockLabelService.Object,
        leaderGate: null,           // null = run unconditionally (no leader election in unit tests)
        _mockLogger.Object,
        gracePeriod: TimeSpan.Zero); // no grace period — sweep immediately

    private static IssueDetail ToDetail(IssueSummary s) =>
        new() { IsAuthorVerified = true, Identifier = s.Identifier, Title = s.Title, Description = "", Labels = s.Labels };

    private static PagedResult<IssueSummary> OnePageOf(params IssueSummary[] items) =>
        new() { Items = items, Page = 1, PageSize = 100, HasMore = false };

    private static PagedResult<IssueSummary> EmptyPage() =>
        new() { Items = [], Page = 1, PageSize = 100, HasMore = false };

    /// <summary>
    /// Wires the provider factory so that each call to CreateIssueProvider returns the provider
    /// for the corresponding sweep pass:
    /// <list type="bullet">
    ///   <item>Call 1 → <paramref name="pass1Provider"/> (agent:state:in-progress scan).</item>
    ///   <item>Call 2 → <paramref name="pass2Provider"/> (agent:state:done scan).</item>
    ///   <item>Call 3 → <paramref name="pass3Provider"/> (agent:state:error scan; defaults to empty).</item>
    ///   <item>Call 4 → <paramref name="pass4Provider"/> (agent:state:needs-refinement scan; defaults to empty).</item>
    /// </list>
    /// Passing <c>null</c> for <paramref name="pass3Provider"/> or <paramref name="pass4Provider"/>
    /// defaults to an empty provider, keeping all existing two-argument call sites unchanged.
    /// </summary>
    // TODO: The providers array has a fixed length of 4 (one slot per sweep pass). If a fifth pass
    // is added without updating this helper, the Returns lambda will throw IndexOutOfRangeException
    // at test runtime rather than producing a meaningful assertion failure. When adding a new pass,
    // update the providers array and add the corresponding parameter here.
    // TODO: callCount++ is a non-atomic read-modify-write. The [Collection("SchedulerTiming")]
    // attribute prevents test-level parallelism today, so no data race is reachable. However, the
    // previous implementation used Interlocked.Increment which was explicitly thread-safe. If this
    // helper is ever used in a context with concurrent CreateIssueProvider calls, replace callCount++
    // with Interlocked.Increment(ref callCount) - 1 to restore safety.
    private void WireProviders(
        IIssueProvider pass1Provider,
        IIssueProvider pass2Provider,
        IIssueProvider? pass3Provider = null,
        IIssueProvider? pass4Provider = null)
    {
        var providers = new[]
        {
            pass1Provider,
            pass2Provider,
            pass3Provider ?? EmptyProvider().Object,
            pass4Provider ?? EmptyProvider().Object
        };
        var callCount = 0;
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(() => providers[callCount++]);
    }

    /// <summary>
    /// Creates a provider that returns <paramref name="item"/> and sets up GetIssueAsync
    /// with the supplied <paramref name="currentLabels"/> (defaults to item.Labels).
    /// </summary>
    private static Mock<IIssueProvider> BuildProvider(IssueSummary item, IReadOnlyList<string>? currentLabels = null)
    {
        var mock = new Mock<IIssueProvider>();
        mock.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePageOf(item));
        mock.Setup(p => p.GetIssueAsync(item.Identifier, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = item.Identifier,
                Title = item.Title,
                Description = "",
                Labels = currentLabels ?? item.Labels
            });
        mock.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return mock;
    }

    /// <summary>Creates a provider that returns an empty list (no issues).</summary>
    private static Mock<IIssueProvider> EmptyProvider()
    {
        var mock = new Mock<IIssueProvider>();
        mock.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptyPage());
        mock.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return mock;
    }

    private OrphanedLabelRecoveryService CreateServiceWithGate(ILeaderGate? leaderGate) => new(
        _mockRunService.Object,
        CreateScopeFactory(),
        _mockProviderFactory.Object,
        _mockLabelService.Object,
        leaderGate,
        _mockLogger.Object,
        TimeSpan.FromMilliseconds(50)); // Short grace period for fast tests

    /// <summary>
    /// Defaults the hosted-service sweep-loop tests rely on: a pipeline config with the sweep interval,
    /// and no templates unless the test configures one.
    /// </summary>
    private void UseHostedServiceDefaults()
    {
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { OrphanedLabelSweepIntervalMinutes = 30 });
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());
    }

    private void SetupTemplateWithProvider(string providerId)
    {
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "Test Template", IssueProviderId = providerId, RepoProviderId = "repo-1" }
            });
    }

    private void SetupProviderConfig(string providerId)
    {
        _mockConfigClient
            .Setup(s => s.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new()
                {
                    Id = providerId,
                    Kind = ProviderKind.Issue,
                    DisplayName = $"Provider {providerId}",
                    ProviderType = "GitHub",
                    Settings = new Dictionary<string, string>()
                }
            });
    }

    private void SetupIssueProvider(string providerId, params IssueSummary[] issues)
    {
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary>
            {
                Items = issues,
                Page = 1,
                PageSize = 100,
                HasMore = false
            });
        mockIssueProvider
            .Setup(p => p.DisposeAsync())
            .Returns(ValueTask.CompletedTask);

        // Default GetIssueAsync: return issue still with agent:state:in-progress (genuinely orphaned).
        // Individual tests can override this via SetupIssueProviderWithGetIssue for specific scenarios.
        foreach (var issue in issues)
        {
            mockIssueProvider
                .Setup(p => p.GetIssueAsync(issue.Identifier, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IssueDetail
                {
                    IsAuthorVerified = true,
                    Identifier = issue.Identifier,
                    Title = issue.Title,
                    Description = "",
                    Labels = issue.Labels
                });
        }

        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == providerId)))
            .Returns(mockIssueProvider.Object);
    }
    public void Dispose()
    {
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }

    // ── Pass 1 (agent:state:in-progress scan with dual-label detection) ──────────

    /// <summary>
    /// An issue carrying both agent:state:in-progress and agent:state:done is detected via Pass 1
    /// (the existing agent:state:in-progress query) and resolved to agent:state:done (higher precedence).
    /// Acceptance criteria: an issue with both labels is resolved without manual intervention.
    /// </summary>
    [Fact]
    public async Task Pass1_WhenInProgressIssueHasDualLabel_ResolvesToDone()
    {
        var issue = new IssueSummary
        {
            Identifier = "42",
            Title = "Dual-label issue",
            Labels = [AgentLabels.InProgress, AgentLabels.Done]
        };

        // Pass 1: in-progress query returns the dual-label issue.
        // Pass 2: done query returns empty (issue "42" has both labels but will already be fixed).
        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:state:done has higher precedence than agent:state:in-progress → keep done.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == "provider-1"),
                It.Is<IssueIdentifier>(i => i.Value == "42"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "dual-label issue must be resolved to agent:state:done (higher precedence)");

        // Verify agent:state:in-progress was never chosen as the winner.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.InProgress,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:in-progress must not be selected when agent:state:done is present");
    }

    /// <summary>
    /// Production scenario: an issue carrying both agent:state:in-progress and agent:state:done appears in BOTH
    /// the Pass 1 agent:state:in-progress query AND the Pass 2 agent:state:done query in the same sweep.
    /// The pass-1-resolved deduplication guard must ensure SwapLabelAsync is called exactly once,
    /// not twice (which could cause a duplicate-add / not-found-remove on the second call).
    /// </summary>
    [Fact]
    public async Task WhenDualLabelIssueAppearsInBothPasses_SwapCalledOnlyOnce()
    {
        var issue = new IssueSummary
        {
            Identifier = "42",
            Title = "Dual-label issue in both passes",
            Labels = [AgentLabels.InProgress, AgentLabels.Done]
        };

        // Both Pass 1 and Pass 2 return the same dual-label issue — the production scenario.
        WireProviders(BuildProvider(issue).Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // The pass-1-resolved guard must prevent Pass 2 from processing the same issue.
        // SwapLabelAsync must be called exactly once across both passes.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "42"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must be called exactly once — Pass 2 must skip the issue already resolved by Pass 1");
    }

    /// <summary>
    /// An issue carrying both agent:state:in-progress and agent:state:error is detected via Pass 1
    /// and resolved to agent:state:error (higher precedence than in-progress).
    /// </summary>
    [Fact]
    public async Task Pass1_WhenInProgressIssueHasInProgressAndError_ResolvesToError()
    {
        var issue = new IssueSummary
        {
            Identifier = "55",
            Title = "In-progress + error dual-label issue",
            Labels = [AgentLabels.InProgress, AgentLabels.Error]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "55"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "agent:state:error has higher precedence than agent:state:in-progress");
    }

    // ── Pass 2 (agent:state:done scan) ───────────────────────────────────────────

    /// <summary>
    /// Pass 2 queries agent:state:done issues. An issue that carries agent:state:done AND agent:state:in-progress
    /// is detected and resolved to agent:state:done.
    /// This covers the scenario where the issue is not in the Pass 1 list (already lost
    /// agent:state:in-progress from the list query's perspective, but GetIssueAsync reveals both).
    /// </summary>
    [Fact]
    public async Task Pass2_WhenDoneIssueHasDualLabel_ResolvesToDone()
    {
        var issue = new IssueSummary
        {
            Identifier = "77",
            Title = "Done + in-progress dual-label",
            Labels = [AgentLabels.Done, AgentLabels.InProgress]
        };

        // Pass 1 (in-progress query): empty — issue not returned here.
        // Pass 2 (done query): returns the dual-label issue.
        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "dual-label issue detected via Pass 2 must be resolved to agent:state:done");
    }

    // ── Single-label issues are not touched ───────────────────────────────

    /// <summary>
    /// An issue with only agent:state:done (single label) must not be touched by the dual-label sweep.
    /// Acceptance criteria: issues with a single valid agent:* label are not touched.
    /// </summary>
    [Fact]
    public async Task Pass2_WhenIssueHasSingleLabel_NotTouched()
    {
        var issue = new IssueSummary
        {
            Identifier = "88",
            Title = "Single-label done issue",
            Labels = [AgentLabels.Done]
        };

        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "single-label issue must not be modified by the dual-label sweep");
    }

    /// <summary>
    /// The list can be out of date: the swap rests on the issue as read again, which has only one status label.
    /// </summary>
    [Fact]
    public async Task Pass2_WhenTheListShowsTwoStatusLabelsButTheIssueHasOne_NotSwapped()
    {
        var issue = new IssueSummary
        {
            Identifier = "43",
            Title = "Stale list",
            Labels = [AgentLabels.Done, AgentLabels.InProgress]
        };
        var provider = BuildProvider(issue, currentLabels: [AgentLabels.Done]);
        WireProviders(EmptyProvider().Object, provider.Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "a label swap must never rest on the list, which can be out of date");
        provider.Verify(p => p.GetIssueAsync("43", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Idempotency ────────────────────────────────────────────────────────

    /// <summary>
    /// Running the sweep twice — first on a dual-label issue, then on the same issue after
    /// it has been resolved to a single label — produces only one swap call in total.
    /// Acceptance criteria: the sweep pass is idempotent.
    /// </summary>
    // TODO: This test verifies idempotency across two separate OrphanedLabelRecoveryService instances
    // (one per CreateService() call) that share the same _mockLabelService. The Times.Once assertion
    // is satisfied because the second instance sees a single-label issue and does nothing. However,
    // this does not strictly verify that a single service instance encountering an already-resolved
    // issue on its second sweep is a no-op — the second instance could skip for an unrelated reason
    // (e.g. a newly introduced early-exit guard) and the test would still pass. A stronger form would
    // reuse the same service instance across both sweeps with re-wired providers.
    [Fact]
    public async Task DualLabel_IdempotentAfterResolution_SecondSweepDoesNothing()
    {
        var dualLabelIssue = new IssueSummary
        {
            Identifier = "42",
            Title = "Dual-label issue",
            Labels = [AgentLabels.InProgress, AgentLabels.Done]
        };

        // First sweep: Pass 1 returns the dual-label issue, Pass 2 returns empty.
        var pass1ProviderFirstSweep = BuildProvider(dualLabelIssue);
        WireProviders(pass1ProviderFirstSweep.Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "42"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "first sweep must resolve the dual-label issue");

        // Second sweep: issue is now single-label (agent:state:done only) after resolution.
        var singleLabelIssue = new IssueSummary
        {
            Identifier = "42",
            Title = "Resolved issue",
            Labels = [AgentLabels.Done]
        };

        // Re-wire: Pass 1 empty, Pass 2 returns single-label issue.
        WireProviders(EmptyProvider().Object, BuildProvider(singleLabelIssue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // Total calls after both sweeps: still 1 (the second sweep did nothing).
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "second sweep must be a no-op when the issue is already resolved to a single label");
    }

    /// <summary>
    /// The list already shows that the issue has only one status label (agent:generated is none), so nothing else is read for it.
    /// </summary>
    [Fact]
    public async Task DualLabelPasses_WhenTheListShowsOneStatusLabel_ReadNothingElse()
    {
        var provider = BuildProvider(new IssueSummary
        {
            Identifier = "42",
            Title = "Finished issue",
            Labels = [AgentLabels.Done, AgentLabels.Generated, "bug"]
        });
        WireProviders(EmptyProvider().Object, provider.Object, provider.Object, provider.Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        provider.Verify(p => p.ListOpenIssuesAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        provider.Verify(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockWorkItemClient.Verify(w => w.IsIssueDistributedAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Defense 3: active WorkItem skips the dual-label sweep ─────────────

    /// <summary>
    /// A dual-label issue with an active WorkItem (live agent running) must not be touched.
    /// Defense 3 applies to both Pass 1 and Pass 2.
    /// </summary>
    [Fact]
    public async Task Pass2_WhenActiveWorkItem_DualLabelIssueSkipped()
    {
        var issue = new IssueSummary
        {
            Identifier = "99",
            Title = "Dual-label with live agent",
            Labels = [AgentLabels.Done, AgentLabels.InProgress]
        };

        // IsIssueDistributedAsync returns true — live agent is processing this issue.
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(id => id.Value == "99"),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "dual-label issue with an active WorkItem must not be modified (Defense 3)");

        // Positive guard: verify the distributed check actually fired (test can't pass vacuously).
        _mockWorkItemClient.Verify(
            w => w.IsIssueDistributedAsync((IssueIdentifier)"99", (ProviderConfigId)"provider-1", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "IsIssueDistributedAsync must have been called to reach the Times.Never assertion above");
    }

    // ── agent:generated coexistence ────────────────────────────────────────

    /// <summary>
    /// An issue with agent:state:in-progress and agent:generated must NOT be flagged as a
    /// dual-label violation. agent:generated is orthogonal and allowed to coexist with any
    /// status label. The issue should follow the normal orphan path (swapped to agent:state:error),
    /// not the dual-label resolution path.
    /// </summary>
    [Fact]
    public async Task Pass1_WhenInProgressPlusGenerated_TreatedAsOrphanNotDualLabel()
    {
        var issue = new IssueSummary
        {
            Identifier = "33",
            Title = "In-progress + generated (valid coexistence)",
            Labels = [AgentLabels.InProgress, AgentLabels.Generated]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // Not treated as dual-label: agent:state:in-progress or agent:generated must not win the
        // precedence contest (agent:generated is excluded from DualLabelResolutionPrecedence).
        // Instead, with only 1 non-generated status label, it falls through to the orphan
        // path and is swapped to agent:state:error.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "33"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "issue with [in-progress, generated] is an orphan (only 1 status label), must be swapped to error via the orphan path");
    }

    // ── Precedence resolution ──────────────────────────────────────────────

    /// <summary>
    /// For each label pair in DualLabelResolutionPrecedence, the label with the lower index
    /// (higher precedence) wins. Parametrised over representative pairs covering all precedence tiers.
    /// </summary>
    // TODO: Several InlineData cases (e.g. Done vs Error, WontDo vs Next, Review vs Epic,
    // EpicApproved vs Epic) do not carry agent:state:in-progress and would NOT be returned by the real
    // in-progress Pass 1 query filter in production — they would only surface via Pass 2 (agent:state:done scan).
    // These cases are wired to Pass 1 only (Pass 2 slot is EmptyProvider), so the test validates that
    // precedence resolution logic is correct once an issue is found, but does NOT verify that the issue
    // is actually discovered by the sweep in production. If the Pass 2 query filter were accidentally
    // changed to exclude these labels, these tests would still pass.
    //
    // TODO: Times.AtLeastOnce is used for the winner assertion rather than Times.Once. If the same issue
    // surfaces in both Pass 1 and Pass 2, SwapLabelAsync could be called twice in one sweep (double-swap).
    // AtLeastOnce masks this scenario. Times.Once with correct provider wiring per case would be a
    // stronger guard against accidental double-resolution.
    [Theory]
    [InlineData(AgentLabels.Done, AgentLabels.InProgress)]        // terminal beats active
    [InlineData(AgentLabels.Done, AgentLabels.Next)]              // terminal beats pre-dispatch
    [InlineData(AgentLabels.Done, AgentLabels.Error)]             // done beats error (lower index = wins)
    [InlineData(AgentLabels.Error, AgentLabels.InProgress)]       // error beats active
    [InlineData(AgentLabels.Done, AgentLabels.NeedsRefinement)]   // done beats needs-refinement
    [InlineData(AgentLabels.Cancelled, AgentLabels.InProgress)]   // cancelled beats active
    [InlineData(AgentLabels.WontDo, AgentLabels.Next)]            // wont-do beats pre-dispatch
    [InlineData(AgentLabels.Review, AgentLabels.Epic)]        // review beats epic
    [InlineData(AgentLabels.EpicApproved, AgentLabels.Epic)]      // epic-approved beats epic
    [InlineData(AgentLabels.InProgress, AgentLabels.Next)]        // in-progress beats next (re-queue path)
    public async Task Precedence_WhenTwoLabelsPresent_HigherPrecedenceWins(
        string expectedWinner, string expectedLoser)
    {
        var issue = new IssueSummary
        {
            Identifier = "200",
            Title = $"Precedence test: {expectedWinner} vs {expectedLoser}",
            // Put the loser first in the array to ensure ordering in the list doesn't influence outcome.
            Labels = [expectedLoser, expectedWinner]
        };

        // Use Pass 1 provider so both the in-progress scan and done scan serve this issue.
        // We need the issue to surface regardless of which label filter is applied.
        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "200"),
                expectedWinner,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            $"expected {expectedWinner} to win over {expectedLoser}");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "200"),
                expectedLoser,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Never,
            $"loser label {expectedLoser} must not be chosen as the winner");
    }

    // ── Pass 1 still handles orphans correctly after refactor ─────────────

    /// <summary>
    /// Regression guard: a genuine single-label agent:state:in-progress orphan (no WorkItem,
    /// not recently completed, still in-progress after re-fetch) must still be swapped
    /// to agent:state:error as before.
    /// </summary>
    [Fact]
    public async Task Pass1_GenuineOrphan_SwappedToError()
    {
        var issue = new IssueSummary
        {
            Identifier = "10",
            Title = "Genuine orphan",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "10"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "genuine orphan must still be swapped to agent:state:error after the dual-label refactor");
    }

    // ── Trackers swept: template trackers plus enabled projects' epic trackers (#3158) ──

    private void SetupTrackers(IReadOnlyList<PipelineJobTemplate> templates, params PipelineProject[] projects)
    {
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates);
        _mockConfigClient
            .Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projects);
    }

    [Fact]
    public async Task EpicTrackerOfAnEnabledProject_IsSwept()
    {
        // provider-1 is only a project's epic tracker: a project epic stuck in agent:state:in-progress there is recovered
        SetupTrackers([], new PipelineProject { Id = "p1", Name = "P1", Enabled = true, EpicIssueProviderId = "provider-1" });
        var epic = new IssueSummary { Identifier = "7", Title = "Stuck epic", Labels = [AgentLabels.InProgress] };
        WireProviders(BuildProvider(epic).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == "provider-1"),
                It.Is<IssueIdentifier>(i => i.Value == "7"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task EpicTrackerOfADisabledProject_IsNotSwept()
    {
        SetupTrackers([], new PipelineProject { Id = "p1", Name = "P1", Enabled = false, EpicIssueProviderId = "provider-1" });
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockProviderFactory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task EpicTrackerThatIsAlsoATemplatesTracker_IsSweptOnce()
    {
        SetupTrackers(
            [new PipelineJobTemplate { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" }],
            new PipelineProject { Id = "p1", Name = "P1", Enabled = true, EpicIssueProviderId = "provider-1" });
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // One tracker, four passes
        _mockProviderFactory.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Exactly(4));
    }

    /// <summary>
    /// Regression guard: Pass 1 must still skip issues that had a terminal label at
    /// GetIssueAsync time (Defense 1 — stale list result), now handled inline in
    /// TryRecoverSingleIssueAsync after the refactor.
    /// </summary>
    [Fact]
    public async Task Pass1_StaleInProgressList_TerminalAtGetIssue_NotSwapped()
    {
        var issue = new IssueSummary
        {
            Identifier = "15",
            Title = "Stale in-progress, actually done",
            Labels = [AgentLabels.InProgress]   // stale list result
        };

        // GetIssueAsync returns the actual current state: already done (single label).
        var provider = BuildProvider(issue, currentLabels: [AgentLabels.Done]);
        WireProviders(provider.Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "stale in-progress list result where issue is now done (single label) must not trigger any swap");

        // Positive guard: GetIssueAsync was called — not a vacuous pass.
        provider.Verify(p => p.GetIssueAsync("15", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    // ── TrySwapToErrorAsync exception / OCE handling ──────────────────────

    /// <summary>
    /// When TrySwapToErrorAsync's inner swap fails (non-OCE), the sweep continues without throwing
    /// and recoveredCount is NOT incremented — the failure was swallowed but the swap did not apply.
    /// </summary>
    [Fact]
    public async Task Pass1_WhenSwapToErrorFails_SweepContinues()
    {
        var issue = new IssueSummary
        {
            Identifier = "orphan-fail",
            Title = "Orphan whose swap fails",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var (service, sink) = CreateServiceWithCapture();

        // Must not throw — failure is non-fatal
        var act = () => service.SweepOnceForTestAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // recoveredCount must be 0: the swap failed so the issue was not recovered.
        var completionEvent = sink.Events
            .FirstOrDefault(e => e.MessageTemplate.Text.Contains("Orphaned label recovery complete"));
        completionEvent.Should().NotBeNull("the completion log must always be emitted");
        // TODO: [WARNING] Properties["Count"].ToString() asserts the rendered string of a Serilog ScalarValue.
        // For an integer property this currently works (renders as bare numeral), but if the log call ever
        // passes recoveredCount as a string instead of an int, ScalarValue.ToString() would return "\"0\""
        // and the assertion would silently fail. Safer: ((ScalarValue)completionEvent!.Properties["Count"]).Value.Should().Be(0)
        completionEvent!.Properties["Count"].ToString().Should().Be("0",
            "a failed swap must not increment recoveredCount");
    }

    /// <summary>
    /// When TrySwapToDualLabelResolutionAsync's inner swap fails (non-OCE), the sweep continues
    /// without throwing and recoveredCount is NOT incremented — the failure was swallowed but the
    /// swap did not apply.
    /// </summary>
    [Fact]
    public async Task Pass2_WhenDualLabelSwapFails_SweepContinues()
    {
        var issue = new IssueSummary
        {
            Identifier = "dual-fail",
            Title = "Dual-label issue whose swap fails",
            Labels = [AgentLabels.Done, AgentLabels.InProgress]
        };

        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var (service, sink) = CreateServiceWithCapture();

        // Must not throw — failure is non-fatal
        var act = () => service.SweepOnceForTestAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // recoveredCount must be 0: the swap failed so the issue was not recovered.
        var completionEvent = sink.Events
            .FirstOrDefault(e => e.MessageTemplate.Text.Contains("Orphaned label recovery complete"));
        completionEvent.Should().NotBeNull("the completion log must always be emitted");
        // TODO: [WARNING] Properties["Count"].ToString() asserts the rendered string of a Serilog ScalarValue.
        // For an integer property this currently works (renders as bare numeral), but if the log call ever
        // passes recoveredCount as a string instead of an int, ScalarValue.ToString() would return "\"0\""
        // and the assertion would silently fail. Safer: ((ScalarValue)completionEvent!.Properties["Count"]).Value.Should().Be(0)
        completionEvent!.Properties["Count"].ToString().Should().Be("0",
            "a failed swap must not increment recoveredCount");
    }

    /// <summary>
    /// Characterization test: OperationCanceledException from TrySwapToErrorAsync propagates out of
    /// ScanProviderAsync, but is caught by the outer sweep-level catch (Exception ex) in SweepOnceForTestAsync.
    /// The sweep therefore completes without throwing — cancellation is observed at the next
    /// ct.ThrowIfCancellationRequested() in the sweep loop, not from the label swap site itself.
    /// </summary>
    [Fact]
    public async Task Pass1_WhenSwapToErrorThrowsOce_SweepDoesNotPropagateOce()
    {
        var issue = new IssueSummary
        {
            Identifier = "orphan-oce",
            Title = "Orphan with OCE on swap",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        using var cts = new CancellationTokenSource();
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .Returns<ProviderConfigId, IssueIdentifier, string, LabelTargetKind, CancellationToken>(
                (_, _, _, _, _) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                });

        // The outer SweepOnceForTestAsync catches Exception from ScanProviderAsync (including OCE),
        // so the sweep itself does not propagate the exception.
        var act = () => CreateService().SweepOnceForTestAsync(cts.Token);
        // TODO: [WARNING] This assertion is too weak: it validates that the outer sweep-level catch absorbs
        // the OCE, not that TrySwapLabelAsync itself propagated OCE (vs swallowing it). If TrySwapLabelAsync
        // were changed to swallow OCE (e.g., SwallowCancellation=true accidentally set), this test would
        // still pass. Consider adding a verify that SwapLabelAsync was called at all, and/or testing
        // TrySwapToErrorAsync in isolation to confirm OCE propagates before the outer sweep catch.
        await act.Should().NotThrowAsync(
            "OCE from label swap propagates through TrySwapToErrorAsync into ScanProviderAsync, " +
            "but is caught by the outer sweep-level catch — the sweep completes without throwing");
    }

    // ── recoveredCount correctness after contract fix ─────────────────────

    /// <summary>
    /// Acceptance criterion: when TrySwapToErrorAsync's inner swap fails non-fatally,
    /// recoveredCount must NOT be incremented. The issue was not recovered — only attempted.
    /// </summary>
    [Fact]
    public async Task Pass1_WhenSwapToErrorFails_RecoveredCountNotIncremented()
    {
        var issue = new IssueSummary
        {
            Identifier = "orphan-count-check",
            Title = "Orphan whose swap fails — count must stay 0",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        // The swap was attempted — verify it was actually called (positive guard: test is not vacuous).
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "orphan-count-check"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must have been called — the issue was an orphan candidate");

        // The swap failed → recoveredCount must be 0.
        var completionEvent = sink.Events
            .FirstOrDefault(e => e.MessageTemplate.Text.Contains("Orphaned label recovery complete"));
        completionEvent.Should().NotBeNull("the completion summary log must always be emitted");
        // TODO: [WARNING] Properties["Count"].ToString() asserts the rendered string of a Serilog ScalarValue.
        // For an integer property this currently works (renders as bare numeral), but if the log call ever
        // passes recoveredCount as a string instead of an int, ScalarValue.ToString() would return "\"0\""
        // and the assertion would silently fail. Safer: ((ScalarValue)completionEvent!.Properties["Count"]).Value.Should().Be(0)
        // TODO: [WARNING] This test has no symmetric success-case counterpart: there is no test asserting that
        // a successful swap (mock returns Task.CompletedTask) produces Count = 1. Without the counterpart,
        // a broken implementation that always logs Count = 0 would pass this test undetected.
        completionEvent!.Properties["Count"].ToString().Should().Be("0",
            "a failed swap must not increment recoveredCount — the issue was not recovered");
    }

    /// <summary>
    /// Acceptance criterion: when TrySwapToDualLabelResolutionAsync's inner swap fails non-fatally,
    /// recoveredCount must NOT be incremented.
    /// </summary>
    [Fact]
    public async Task Pass2_WhenDualLabelSwapFails_RecoveredCountNotIncremented()
    {
        var issue = new IssueSummary
        {
            Identifier = "dual-count-check",
            Title = "Dual-label whose swap fails — count must stay 0",
            Labels = [AgentLabels.Done, AgentLabels.InProgress]
        };

        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        // The swap was attempted — positive guard.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "dual-count-check"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must have been called — the issue was a dual-label candidate");

        // The swap failed → recoveredCount must be 0.
        var completionEvent = sink.Events
            .FirstOrDefault(e => e.MessageTemplate.Text.Contains("Orphaned label recovery complete"));
        completionEvent.Should().NotBeNull("the completion summary log must always be emitted");
        // TODO: [WARNING] Properties["Count"].ToString() asserts the rendered string of a Serilog ScalarValue.
        // For an integer property this currently works (renders as bare numeral), but if the log call ever
        // passes recoveredCount as a string instead of an int, ScalarValue.ToString() would return "\"0\""
        // and the assertion would silently fail. Safer: ((ScalarValue)completionEvent!.Properties["Count"]).Value.Should().Be(0)
        // TODO: [WARNING] This test has no symmetric success-case counterpart: there is no test asserting that
        // a successful swap (mock returns Task.CompletedTask) produces Count = 1. Without the counterpart,
        // a broken implementation that always logs Count = 0 would pass this test undetected.
        completionEvent!.Properties["Count"].ToString().Should().Be("0",
            "a failed swap must not increment recoveredCount — the issue was not recovered");
    }

    // ── Pass 3 (agent:state:error scan) ──────────────────────────────────────────

    /// <summary>
    /// Acceptance criterion: an issue bearing {agent:state:error, agent:next} is detected via Pass 3
    /// (the new agent:state:error query) and resolved to agent:state:error (higher precedence wins).
    /// This is the primary production scenario described in issue #3039.
    /// </summary>
    [Fact]
    public async Task Pass3_WhenErrorIssueHasDualLabelWithNext_ResolvesToError()
    {
        var issue = new IssueSummary
        {
            Identifier = "301",
            Title = "Error + next dual-label issue",
            Labels = [AgentLabels.Error, AgentLabels.Next]
        };

        // Pass 1 (in-progress query): empty — no in-progress label.
        // Pass 2 (done query): empty — no done label.
        // Pass 3 (error query): returns the dual-label issue.
        // Pass 4 (needs-refinement query): empty.
        WireProviders(EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:state:error (index 1) beats agent:next (index 9) in DualLabelResolutionPrecedence → keep error.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "301"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "dual-label {error, next} issue detected via Pass 3 must be resolved to agent:state:error");

        // Verify agent:next was never chosen as the winner.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "301"),
                AgentLabels.Next,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:next must not be selected as the winner when agent:state:error is present");
    }

    /// <summary>
    /// An issue with only agent:state:error (single label) must not be touched by Pass 3.
    /// </summary>
    [Fact]
    public async Task Pass3_SingleLabelError_NotTouched()
    {
        var issue = new IssueSummary
        {
            Identifier = "302",
            Title = "Single-label error issue",
            Labels = [AgentLabels.Error]
        };

        WireProviders(EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "single-label agent:state:error issue must not be modified by Pass 3");
    }

    /// <summary>
    /// Defense 3: a dual-label {agent:state:error, agent:next} issue with an active WorkItem
    /// must not be touched by Pass 3.
    /// </summary>
    [Fact]
    public async Task Pass3_WhenActiveWorkItem_DualLabelErrorNextSkipped()
    {
        var issue = new IssueSummary
        {
            Identifier = "303",
            Title = "Error + next with live agent",
            Labels = [AgentLabels.Error, AgentLabels.Next]
        };

        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(id => id.Value == "303"),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        WireProviders(EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "dual-label {error, next} issue with an active WorkItem must not be modified (Defense 3)");

        // Positive guard: verify the distributed check fired.
        _mockWorkItemClient.Verify(
            w => w.IsIssueDistributedAsync((IssueIdentifier)"303", (ProviderConfigId)"provider-1", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "IsIssueDistributedAsync must have been called to reach the Times.Never assertion above");
    }

    /// <summary>
    /// Per-issue failure isolation: a swap failure in Pass 3 must not abort the sweep.
    /// </summary>
    // TODO: This test only asserts that no exception propagates. It does not verify that the sweep
    // continued past the failing issue (e.g. that Pass 4 still ran or that a second issue in Pass 3
    // would have been attempted). A broken implementation that exits the foreach after catching the
    // swap failure — rather than continuing — would still pass this test. Consider adding a second
    // issue to Pass 3 or asserting that Pass 4 ran, mirroring the secondary assertion in
    // Pass2_WhenDualLabelSwapFails_SweepContinues (which also checks recoveredCount via the log).
    [Fact]
    public async Task Pass3_WhenSwapFails_SweepContinues()
    {
        var issue = new IssueSummary
        {
            Identifier = "304",
            Title = "Error + next whose swap fails",
            Labels = [AgentLabels.Error, AgentLabels.Next]
        };

        WireProviders(EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object, EmptyProvider().Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);
        await act.Should().NotThrowAsync("swap failure in Pass 3 must be non-fatal — sweep must continue");
    }

    /// <summary>
    /// Cross-pass deduplication (Pass 1 → Pass 3): an issue with {agent:state:in-progress, agent:state:error}
    /// appears in both Pass 1 (agent:state:in-progress query) and Pass 3 (agent:state:error query). Pass 1
    /// resolves it and records the identifier in the shared set; Pass 3 must skip it. SwapLabelAsync
    /// must be called exactly once across the entire sweep.
    /// </summary>
    [Fact]
    public async Task WhenInProgressErrorIssueAppearsInBothPass1AndPass3_SwapCalledOnlyOnce()
    {
        var issue = new IssueSummary
        {
            Identifier = "305",
            Title = "In-progress + error dual-label in both Pass 1 and Pass 3",
            Labels = [AgentLabels.InProgress, AgentLabels.Error]
        };

        // Pass 1 (in-progress query): returns the issue — Pass 1 resolves it first.
        // Pass 2 (done query): empty.
        // Pass 3 (error query): returns the same issue — must be skipped via the shared resolvedIdentifiers set.
        // Pass 4 (needs-refinement query): empty.
        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object, BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // resolvedIdentifiers guard must prevent Pass 3 from re-processing the same issue.
        // SwapLabelAsync must be called exactly once across both passes.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "305"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must be called exactly once — Pass 3 must skip the issue already resolved by Pass 1");
    }

    /// <summary>
    /// Cross-pass deduplication (Pass 2 → Pass 3): an issue with {agent:state:done, agent:state:error} appears
    /// in both Pass 2 (agent:state:done query) and Pass 3 (agent:state:error query). Pass 2 resolves it and must
    /// record the identifier in the shared set so Pass 3 skips it. SwapLabelAsync must be called
    /// exactly once across the entire sweep.
    /// This test fails before the fix (Pass 2 never wrote to the set, so Pass 3 double-swaps) and
    /// passes after (Pass 2 adds the identifier on success).
    /// </summary>
    [Fact]
    public async Task WhenDoneErrorIssueAppearsInBothPass2AndPass3_SwapCalledOnlyOnce()
    {
        // Issue carries {agent:state:done, agent:state:error} — both Pass 2 (done query) and Pass 3 (error query) return it.
        var issue = new IssueSummary
        {
            Identifier = "500",
            Title = "Done + error dual-label in both Pass 2 and Pass 3",
            Labels = [AgentLabels.Done, AgentLabels.Error]
        };

        // Pass 1 (in-progress query): empty — no in-progress label.
        // Pass 2 (done query): returns the issue.
        // Pass 3 (error query): also returns the same issue.
        // Pass 4 (needs-refinement query): empty.
        // TODO: BuildProvider returns the original label set for GetIssueAsync even after Pass 2 has
        // resolved the issue. In production the issue would have only one label post-resolution, but
        // the mock does not model that post-resolution state. If the fix were partially wrong in a way
        // that skips resolvedIdentifiers.Add but the re-fetch happened to return a single label, the
        // test could pass spuriously. This is an accepted limitation of the unit-test mock fidelity
        // (same pattern exists in the pre-existing WhenInProgressErrorIssueAppearsInBothPass1AndPass3
        // test). A higher-fidelity mock could update the label list after SwapLabelAsync is called.
        WireProviders(EmptyProvider().Object, BuildProvider(issue).Object, BuildProvider(issue).Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // The resolvedIdentifiers guard must prevent Pass 3 from re-processing the issue resolved by Pass 2.
        // agent:state:done (index 0) wins over agent:state:error (index 1) per DualLabelResolutionPrecedence.
        // TODO: Times.Once passes on both "exactly 1 call" and does NOT pass on zero calls (Moq throws),
        // but a failure message of "called exactly once — Pass 3 must skip…" is misleading when the swap
        // fires zero times (e.g. if GetIssueAsync returns a single-label issue unexpectedly). Consider
        // pairing this with a Times.Never on AgentLabels.Error and/or an explicit AtLeastOnce guard to
        // make failure messages unambiguous. See also the analogous gap in WhenInProgressErrorIssueAppearsInBothPass1AndPass3.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "500"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must be called exactly once — Pass 3 must skip the issue already resolved by Pass 2");
    }

    /// <summary>
    /// Cross-pass deduplication (Pass 3 → Pass 4): an issue with {agent:state:error, agent:state:needs-refinement}
    /// appears in both Pass 3 (agent:state:error query) and Pass 4 (agent:state:needs-refinement query). Pass 3
    /// resolves it and must record the identifier so Pass 4 skips it. SwapLabelAsync must be called
    /// exactly once across the entire sweep.
    /// This test fails before the fix and passes after.
    /// </summary>
    [Fact]
    public async Task WhenErrorNeedsRefinementIssueAppearsInBothPass3AndPass4_SwapCalledOnlyOnce()
    {
        var issue = new IssueSummary
        {
            Identifier = "501",
            Title = "Error + needs-refinement dual-label in both Pass 3 and Pass 4",
            Labels = [AgentLabels.Error, AgentLabels.NeedsRefinement]
        };

        // Pass 1 empty, Pass 2 empty, Pass 3 (error query): issue, Pass 4 (needs-refinement query): same issue.
        // TODO: BuildProvider returns the original label set for GetIssueAsync even after Pass 3 has
        // resolved the issue. The mock does not model the post-resolution single-label state — same
        // limitation as in WhenDoneErrorIssueAppearsInBothPass2AndPass3_SwapCalledOnlyOnce. A
        // higher-fidelity mock could update labels after SwapLabelAsync is invoked.
        WireProviders(EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:state:error (index 1) beats agent:state:needs-refinement (index 2) per DualLabelResolutionPrecedence.
        // TODO: Times.Once assertion has the same diagnostic-ambiguity risk as in
        // WhenDoneErrorIssueAppearsInBothPass2AndPass3_SwapCalledOnlyOnce — a zero-call failure would
        // show a misleading "must skip" message. Consider pairing with Times.Never on AgentLabels.NeedsRefinement.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "501"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "SwapLabelAsync must be called exactly once — Pass 4 must skip the issue already resolved by Pass 3");
    }

    // ── Pass 4 (agent:state:needs-refinement scan) ───────────────────────────────

    /// <summary>
    /// Acceptance criterion: an issue bearing {agent:state:needs-refinement, agent:next} is detected via
    /// Pass 4 (the new agent:state:needs-refinement query) and resolved to agent:state:needs-refinement.
    /// This is the second primary scenario described in issue #3039.
    /// </summary>
    [Fact]
    public async Task Pass4_WhenNeedsRefinementIssueHasDualLabelWithNext_ResolvesNeedsRefinement()
    {
        var issue = new IssueSummary
        {
            Identifier = "401",
            Title = "Needs-refinement + next dual-label issue",
            Labels = [AgentLabels.NeedsRefinement, AgentLabels.Next]
        };

        // All passes empty except Pass 4.
        WireProviders(EmptyProvider().Object, EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:state:needs-refinement (index 2) beats agent:next (index 9) → keep needs-refinement.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "401"),
                AgentLabels.NeedsRefinement,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "dual-label {needs-refinement, next} issue detected via Pass 4 must be resolved to agent:state:needs-refinement");

        // Verify agent:next was never chosen as the winner.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "401"),
                AgentLabels.Next,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:next must not be selected as the winner when agent:state:needs-refinement is present");
    }

    /// <summary>
    /// Defense 3: a dual-label {agent:state:needs-refinement, agent:next} issue with an active WorkItem
    /// must not be touched by Pass 4.
    /// </summary>
    [Fact]
    public async Task Pass4_WhenActiveWorkItem_DualLabelNeedsRefinementNextSkipped()
    {
        var issue = new IssueSummary
        {
            Identifier = "402",
            Title = "Needs-refinement + next with live agent",
            Labels = [AgentLabels.NeedsRefinement, AgentLabels.Next]
        };

        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(id => id.Value == "402"),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        WireProviders(EmptyProvider().Object, EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "dual-label {needs-refinement, next} issue with an active WorkItem must not be modified (Defense 3)");

        // Positive guard: verify the distributed check fired.
        _mockWorkItemClient.Verify(
            w => w.IsIssueDistributedAsync((IssueIdentifier)"402", (ProviderConfigId)"provider-1", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "IsIssueDistributedAsync must have been called to reach the Times.Never assertion above");
    }

    /// <summary>
    /// Per-issue failure isolation: a swap failure in Pass 4 must not abort the sweep.
    /// </summary>
    // TODO: This test only asserts that no exception propagates. It does not verify that the sweep
    // continued past the failing issue or that subsequent operations executed. A broken implementation
    // that exits the foreach after catching the swap failure — rather than continuing — would still
    // pass this test. Consider adding a second issue to Pass 4 or verifying continuation via a log
    // assertion, mirroring the secondary assertion in Pass2_WhenDualLabelSwapFails_SweepContinues.
    [Fact]
    public async Task Pass4_WhenSwapFails_SweepContinues()
    {
        var issue = new IssueSummary
        {
            Identifier = "403",
            Title = "Needs-refinement + next whose swap fails",
            Labels = [AgentLabels.NeedsRefinement, AgentLabels.Next]
        };

        WireProviders(EmptyProvider().Object, EmptyProvider().Object, EmptyProvider().Object, BuildProvider(issue).Object);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);
        await act.Should().NotThrowAsync("swap failure in Pass 4 must be non-fatal — sweep must continue");
    }

    // ── Hosted service sweep loop ───────────────────────────────────

    [Fact]
    public async Task Sweep_SwapsOrphanedIssues()
    {
        UseHostedServiceDefaults();

        // Arrange: one template with one provider, one orphaned issue
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "42",
            Title = "Orphaned issue",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("42", "provider-1"))
            .Returns(false);

        var labelSwapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "42", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => labelSwapCalled.TrySetResult());

        // Act: start the service (grace period is 60s, but we'll cancel after the swap)
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(labelSwapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        // Assert: the swap was called
        completed.Should().BeSameAs(labelSwapCalled.Task, "SwapLabelAsync should have been called after grace period");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_SkipsActiveRuns()
    {
        UseHostedServiceDefaults();

        // Arrange: one template, one issue that IS being processed
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "42",
            Title = "Active issue",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("42", "provider-1"))
            .Returns(true);

        // Gate on the IsIssueBeingProcessed call — fires when the sweep has reached this check,
        // meaning it is deterministically past any point where a swap could be triggered.
        var sweepReachedCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("42", "provider-1"))
            .Returns(true)
            .Callback(() => sweepReachedCheck.TrySetResult());

        // Act: start service, wait for the sweep to reach the IsIssueBeingProcessed check
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(sweepReachedCheck.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(sweepReachedCheck.Task, "sweep must reach the IsIssueBeingProcessed check");

        // Brief yield so any async continuations after the check complete
        await Task.Yield();

        // Assert: SwapLabelAsync was NOT called — active run was skipped
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_ContinuesOnLabelSwapFailure()
    {
        UseHostedServiceDefaults();

        // Arrange: two orphaned issues, first swap throws, second should still succeed
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1",
            new IssueSummary { Identifier = "1", Title = "Issue 1", Labels = new[] { "agent:state:in-progress" } },
            new IssueSummary { Identifier = "2", Title = "Issue 2", Labels = new[] { "agent:state:in-progress" } });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()))
            .Returns(false);

        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "1", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub API error"));

        var secondSwapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "2", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => secondSwapCalled.TrySetResult());

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(secondSwapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        // Assert: second issue was still processed despite first failure
        completed.Should().BeSameAs(secondSwapCalled.Task, "Second swap should succeed despite first failure");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_ContinuesOnProviderScanFailure()
    {
        UseHostedServiceDefaults();

        // Arrange: two providers, first throws at provider factory, second should still be scanned
        var templates = new List<PipelineJobTemplate>
        {
            new() { Id = "t1", Name = "Template 1", IssueProviderId = "provider-1", RepoProviderId = "r1" },
            new() { Id = "t2", Name = "Template 2", IssueProviderId = "provider-2", RepoProviderId = "r2" }
        };
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates);

        // Both providers configured
        _mockConfigClient
            .Setup(s => s.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "provider-1", Kind = ProviderKind.Issue, DisplayName = "Provider 1", ProviderType = "GitHub", Settings = new Dictionary<string, string>() },
                new() { Id = "provider-2", Kind = ProviderKind.Issue, DisplayName = "Provider 2", ProviderType = "GitHub", Settings = new Dictionary<string, string>() }
            });

        // Provider-1 factory throws (simulates scan failure)
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "provider-1")))
            .Throws(new InvalidOperationException("Provider unavailable"));

        // Provider-2 succeeds
        SetupIssueProvider("provider-2", new IssueSummary
        {
            Identifier = "99",
            Title = "Orphaned",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("99", "provider-2"))
            .Returns(false);

        var swapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-2", "99", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => swapCalled.TrySetResult());

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(swapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        // Assert: second provider was scanned despite first failure
        completed.Should().BeSameAs(swapCalled.Task, "Second provider should be scanned despite first provider failure");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task NoTemplates_SkipsSweep()
    {
        UseHostedServiceDefaults();

        // Arrange: no templates configured (default mock returns empty)
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()))
            .Returns(false);

        // Gate: GetAllTemplatesAsync is always called at the start of each sweep.
        // When it returns (empty), the sweep is complete — no providers will be scanned.
        var sweepCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>())
            .Callback(() => sweepCompleted.TrySetResult());

        // Act: start and wait for the sweep to complete
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(sweepCompleted.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(sweepCompleted.Task, "sweep must complete after grace period");

        // Brief yield so any async continuations after GetAllTemplatesAsync complete
        await Task.Yield();

        // Assert: no provider scans attempted
        _mockConfigClient.Verify(
            s => s.GetProviderConfigsWithSecretsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MultipleProviders_ScansAll()
    {
        UseHostedServiceDefaults();

        // Arrange: two templates with different providers
        var templates = new List<PipelineJobTemplate>
        {
            new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "r1" },
            new() { Id = "t2", Name = "T2", IssueProviderId = "provider-2", RepoProviderId = "r2" }
        };
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates);

        // Both providers in one GetProviderConfigsWithSecretsAsync call (method returns full list).
        // The recovery service calls the provider APIs directly, so it needs live tokens — the
        // masked GetProviderConfigsAsync form would hand it "****" instead of a usable credential.
        _mockConfigClient
            .Setup(s => s.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "provider-1", Kind = ProviderKind.Issue, DisplayName = "Provider 1", ProviderType = "GitHub", Settings = new Dictionary<string, string>() },
                new() { Id = "provider-2", Kind = ProviderKind.Issue, DisplayName = "Provider 2", ProviderType = "GitHub", Settings = new Dictionary<string, string>() }
            });
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "10",
            Title = "Issue A",
            Labels = InProgressLabels
        });
        SetupIssueProvider("provider-2", new IssueSummary
        {
            Identifier = "20",
            Title = "Issue B",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()))
            .Returns(false);

        var swapCount = 0;
        var allSwapsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() =>
            {
                if (Interlocked.Increment(ref swapCount) >= 2)
                    allSwapsDone.TrySetResult();
            });

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(allSwapsDone.Task, Task.Delay(TimeSpan.FromSeconds(90)));

        // Assert: both providers were scanned
        completed.Should().BeSameAs(allSwapsDone.Task, "Both providers should be scanned");
        _mockLabelService.Verify(
            l => l.SwapLabelAsync("provider-1", "10", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.Verify(
            l => l.SwapLabelAsync("provider-2", "20", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ConfigIntervalBelowMinimum_ClampedWithWarning()
    {
        UseHostedServiceDefaults();

        // Arrange: config with interval below minimum (1 minute < 5 minute minimum)
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { OrphanedLabelSweepIntervalMinutes = 1 });

        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1"); // no issues

        // Track sweep calls to verify the service starts with a valid interval
        var sweepCount = 0;
        var firstSweepDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "r1" }
            })
            .Callback(() =>
            {
                if (Interlocked.Increment(ref sweepCount) == 1)
                    firstSweepDone.TrySetResult();
            });

        // Act: start service — it should not throw despite bad config value
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(firstSweepDone.Task, Task.Delay(TimeSpan.FromSeconds(90)));

        // Assert: service started successfully (no ArgumentOutOfRangeException from PeriodicTimer)
        completed.Should().BeSameAs(firstSweepDone.Task, "Service should start and perform first sweep despite low interval config");
        // TODO: Assert that a warning was logged containing the clamping message (e.g., verify
        // _mockLogger received a Warning call mentioning "below minimum" and the clamped value).

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Cancellation_StopsGracefully()
    {
        UseHostedServiceDefaults();

        // Arrange: empty templates
        using var service = CreateServiceWithGate(null);

        // Act: start and immediately cancel
        await service.StartAsync(_cts.Token);
        _cts.Cancel();

        // Assert: stop completes without exception
        var stopTask = service.StopAsync(CancellationToken.None);
        await stopTask.WaitAsync(TimeSpan.FromSeconds(30));
        stopTask.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task DeduplicatesProviderIds()
    {
        UseHostedServiceDefaults();

        // Arrange: two templates with the SAME provider ID
        var templates = new List<PipelineJobTemplate>
        {
            new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "r1" },
            new() { Id = "t2", Name = "T2", IssueProviderId = "provider-1", RepoProviderId = "r2" }
        };
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates);

        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "5",
            Title = "Issue",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("5", "provider-1"))
            .Returns(false);

        var swapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "5", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => swapCalled.TrySetResult());

        // Track when the full sweep (all four passes) has completed by counting
        // GetProviderConfigsWithSecretsAsync calls. Passes 1, 2, 3, and 4 each call it once,
        // so the 4th call signals that the entire sweep is done.
        var allPassesCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerConfigCallCount = 0;
        _mockConfigClient
            .Setup(s => s.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new()
                {
                    Id = "provider-1",
                    Kind = ProviderKind.Issue,
                    DisplayName = "Provider provider-1",
                    ProviderType = "GitHub",
                    Settings = new Dictionary<string, string>()
                }
            })
            .Callback(() =>
            {
                if (Interlocked.Increment(ref providerConfigCallCount) >= 4)
                    allPassesCompleted.TrySetResult();
            });

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(swapCalled.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        completed.Should().BeSameAs(swapCalled.Task,
            "SwapLabelAsync should have been called — if this timed out, the sweep either " +
            "never ran or the issue was incorrectly skipped by one of the defense checks");

        // Wait for all passes to finish before asserting the call count. Pass 1 fires SwapLabelAsync
        // (the signal above), but Passes 2, 3, and 4 run afterward. Asserting immediately after Pass 1 is a
        // race — the remaining GetProviderConfigsWithSecretsAsync calls may not have occurred yet.
        var allCompleted = await Task.WhenAny(allPassesCompleted.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        allCompleted.Should().BeSameAs(allPassesCompleted.Task,
            "All four sweep passes should have completed within the timeout");

        // Assert: provider config was loaded four times (once per pass: Pass 1, 2, 3, 4) but NOT
        // eight times (which would happen without deduplication of the two templates sharing provider-1).
        // This assertion is tied to the current implementation detail of exactly 4 scan passes.
        // If passes are added or removed, update this count to numberOfPasses * 1 (deduplication
        // ensures each provider is scanned once per pass regardless of how many templates share it).
        _mockConfigClient.Verify(
            s => s.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()),
            Times.Exactly(4));

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PeriodicSweep_ServiceRemainsRunningAfterFirstSweep()
    {
        UseHostedServiceDefaults();

        // Arrange: set up a valid config and provider so the first sweep completes successfully
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1"); // no issues

        var sweepCount = 0;
        _mockConfigClient
            .Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "r1" }
            })
            .Callback(() => Interlocked.Increment(ref sweepCount));

        // Gate on the interval load, not on the sweep start: the service loads the config only after
        // the first sweep has completed, so every assertion below is already settled when this fires.
        var intervalLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { OrphanedLabelSweepIntervalMinutes = 30 })
            .Callback(() => intervalLoaded.TrySetResult());

        // Act: start the service and wait for the first sweep to complete
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(intervalLoaded.Task, Task.Delay(TimeSpan.FromSeconds(90)));
        completed.Should().BeSameAs(intervalLoaded.Task,
            "First sweep should complete after grace period and the periodic interval should be loaded");

        // Assert: after the first sweep, the service is still running (entered periodic loop).
        // The old single-run implementation would have ExecuteTask completed here.
        // With periodic behavior, ExecuteTask remains incomplete until cancellation.
        // The short settle only gives a loop that wrongly exits after loading the config time to
        // complete ExecuteTask; nothing asserted here depends on it.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        service.ExecuteTask!.IsCompleted.Should().BeFalse(
            "Service should remain running in the periodic loop after first sweep — " +
            "if it completed, the periodic timer was never entered");

        // Verify exactly one sweep ran (the initial sweep), proving the service is now
        // waiting for the next timer tick rather than exiting or looping without a timer.
        sweepCount.Should().Be(1,
            "Only the initial sweep should have run — the service should be blocked on " +
            "PeriodicTimer.WaitForNextTickAsync, not completing or spinning");

        // Verify config was loaded exactly once to establish the timer interval
        _mockConfigClient.Verify(
            c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()),
            Times.Once,
            "Config should be loaded exactly once after first sweep to determine periodic interval");

        // Verify cancellation causes the service to exit cleanly from the timer loop
        _cts.Cancel();
        var stopTask = service.StopAsync(CancellationToken.None);
        await stopTask.WaitAsync(TimeSpan.FromSeconds(30));
        stopTask.IsCompletedSuccessfully.Should().BeTrue(
            "Service should stop gracefully when cancelled while waiting for timer tick");
    }

    [Fact]
    public async Task Sweep_SkipsRecentlyCompletedIssue_RaceConditionReproduction()
    {
        UseHostedServiceDefaults();

        // Reproduces the race: run completes → removal from active tracking → sweep fires
        // → should NOT swap to agent:state:error (acceptance criteria #3)
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "1635",
            Title = "Issue with race",
            Labels = InProgressLabels
        });

        // Run was already removed from active tracking (simulates the race window)
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("1635", "provider-1"))
            .Returns(false);

        // Gate: WasRecentlyCompleted is called during the sweep — fires when sweep has evaluated this issue
        var sweepCheckedRecent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("1635", "provider-1"))
            .Returns(true)
            .Callback(() => sweepCheckedRecent.TrySetResult());

        // Act: start the service and wait for sweep to reach the recent-completion check
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(sweepCheckedRecent.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(sweepCheckedRecent.Task, "sweep must reach the WasRecentlyCompleted check");

        // Brief yield so async continuations after the check complete
        await Task.Yield();

        // Assert: SwapLabelAsync was NOT called — grace period protected the issue
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_SkipsIssueWithActiveWorkItem_Defense3()
    {
        UseHostedServiceDefaults();

        // Reproduces the false-positive: agent:state:in-progress issue has a live WorkItem in Postgres
        // (agent connected and running), but SchedulerRunQueryService.IsIssueBeingProcessed always
        // returns false. Without Defense 3, the recovery service would swap to agent:state:error.
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "2087",
            Title = "Active issue with live agent",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("2087", "provider-1"))
            .Returns(false); // always false in Scheduler

        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("2087", "provider-1"))
            .Returns(false);

        // Gate: IsIssueDistributedAsync is the Defense 3 check — fires when sweep evaluated this issue
        var defense3Checked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync((IssueIdentifier)"2087", (ProviderConfigId)"provider-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Callback(() => defense3Checked.TrySetResult());

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(defense3Checked.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(defense3Checked.Task, "sweep must reach the IsIssueDistributedAsync check");

        // Brief yield so async continuations after the check complete
        await Task.Yield();

        // Assert: SwapLabelAsync was NOT called — live WorkItem blocked the false-positive
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "Defense 3 must prevent swapping to agent:state:error when a live WorkItem exists");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_WhenDefense3ApiFails_SkipsIssueFailSafe()
    {
        UseHostedServiceDefaults();

        // If IsIssueDistributedAsync throws (API unreachable), the service must NOT swap to
        // agent:state:error — it should skip the issue to avoid false-positives.
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "2087",
            Title = "Issue — API check unavailable",
            Labels = InProgressLabels
        });

        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("2087", "provider-1"))
            .Returns(false);

        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("2087", "provider-1"))
            .Returns(false);

        // Gate: Defense 3 throws — fires when sweep has attempted the API check
        var defense3Attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync((IssueIdentifier)"2087", (ProviderConfigId)"provider-1", It.IsAny<CancellationToken>()))
            .Callback(() => defense3Attempted.TrySetResult())
            .ThrowsAsync(new HttpRequestException("API unreachable"));

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(defense3Attempted.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(defense3Attempted.Task, "sweep must attempt the IsIssueDistributedAsync check");

        // Brief yield so the exception-handling async continuations after the throw complete
        await Task.Yield();

        // Assert: SwapLabelAsync was NOT called — fail-safe skips on API error
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "Defense 3 API failure must not cause a false-positive agent:state:error swap");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_SkipsIssueWithTerminalLabel_DespiteStaleListResult()
    {
        UseHostedServiceDefaults();

        // Acceptance criteria #1: verifies current labels before swapping — skips if already terminal.
        // Simulates GitHub API eventual consistency: ListOpenIssuesAsync returns stale agent:state:in-progress,
        // but GetIssueAsync confirms the issue already has agent:state:done.
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary>
            {
                Items = new[] { new IssueSummary
                {
                    Identifier = "1635",
                    Title = "Completed issue (stale list)",
                    Labels = InProgressLabels // stale — GitHub hasn't reflected label swap yet
                }},
                Page = 1,
                PageSize = 100,
                HasMore = false
            });
        // GetIssueAsync returns the ACTUAL current state — already has agent:state:done
        var getIssueCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("1635", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "1635",
                Title = "Completed issue",
                Description = "",
                Labels = new[] { AgentLabels.Done }
            })
            .Callback(() => getIssueCalled.TrySetResult());
        mockIssueProvider
            .Setup(p => p.DisposeAsync())
            .Returns(ValueTask.CompletedTask);

        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "provider-1")))
            .Returns(mockIssueProvider.Object);

        // Run was already removed from active tracking
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("1635", "provider-1"))
            .Returns(false);

        // Not recently completed (tests the label check path specifically)
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("1635", "provider-1"))
            .Returns(false);

        // Act: start the service and wait for GetIssueAsync to be called (deterministic sync)
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(getIssueCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(getIssueCalled.Task, "GetIssueAsync should have been called after grace period");

        // Assert: SwapLabelAsync was NOT called — terminal label detected via GetIssueAsync
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Verify GetIssueAsync WAS called (the label check path was exercised).
        mockIssueProvider.Verify(
            p => p.GetIssueAsync("1635", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_SkipsIssueWithEpicReviewLabel_DefenseOne()
    {
        UseHostedServiceDefaults();

        // Verifies that agent:state:review is recognised as a terminal label by Defense 1.
        // Simulates the narrow crash window: ListOpenIssuesAsync returns stale agent:state:in-progress,
        // but GetIssueAsync confirms the issue already has agent:state:review (plan posted, awaiting approval).
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary>
            {
                Items = new[] { new IssueSummary
                {
                    Identifier = "2481",
                    Title = "Epic issue awaiting plan approval (stale list)",
                    Labels = InProgressLabels // stale — GitHub hasn't reflected label swap yet
                }},
                Page = 1,
                PageSize = 100,
                HasMore = false
            });

        // GetIssueAsync returns the ACTUAL current state — already has agent:state:review
        var getIssueCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("2481", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "2481",
                Title = "Epic issue awaiting plan approval",
                Description = "",
                Labels = new[] { AgentLabels.Review }
            })
            .Callback(() => getIssueCalled.TrySetResult());
        mockIssueProvider
            .Setup(p => p.DisposeAsync())
            .Returns(ValueTask.CompletedTask);

        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "provider-1")))
            .Returns(mockIssueProvider.Object);

        // Run was already removed from active tracking
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("2481", "provider-1"))
            .Returns(false);

        // Not recently completed (tests the label check path specifically)
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("2481", "provider-1"))
            .Returns(false);

        // Act: start the service and wait for GetIssueAsync to be called (deterministic sync)
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(getIssueCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(getIssueCalled.Task, "GetIssueAsync should have been called after grace period");

        // TODO: This negative assertion has a potential race — GetIssueAsync has fired but the branch
        // that would call SwapLabelAsync (if Review were absent from TerminalLabels) may not have
        // had time to execute yet, so Times.Never could spuriously pass on a fast machine after a
        // revert. Consider adding a short post-trigger delay or a second TCS signalled after the
        // terminal-label branch resolves to make the assertion reliably deterministic. The same
        // pattern exists in the analogous Sweep_SkipsIssueWithTerminalLabel_DespiteStaleListResult test.

        // Assert: SwapLabelAsync was NOT called — agent:state:review is a terminal label, Defense 1 skips it
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Verify GetIssueAsync WAS called (the Defense 1 label check path was exercised).
        mockIssueProvider.Verify(
            p => p.GetIssueAsync("2481", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Sweep_RecoversGenuinelyOrphanedIssue()
    {
        UseHostedServiceDefaults();

        // Acceptance criteria #4: genuinely orphaned issues (no recent completion, still agent:state:in-progress)
        // ARE still recovered.
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "500",
            Title = "Genuinely orphaned issue",
            Labels = InProgressLabels
        });

        // No active run
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed("500", "provider-1"))
            .Returns(false);

        // Not recently completed
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted("500", "provider-1"))
            .Returns(false);

        // GetIssueAsync confirms still in-progress (genuinely stuck)
        // This is already set up by SetupIssueProvider's default GetIssueAsync mock

        var swapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "500", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => swapCalled.TrySetResult());

        // Act
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(swapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        // Assert: genuinely orphaned issue IS recovered
        completed.Should().BeSameAs(swapCalled.Task, "Genuinely orphaned issue should be swapped to agent:state:error");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }


    // ── Sweep: latest-outcome Succeeded check ────────────────────────────

    /// <summary>
    /// When the orphan sweep encounters an issue whose latest work item is Succeeded (hub
    /// completion report was lost), it must swap to agent:state:done — not agent:state:error.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestSucceeded_SwapsToDone()
    {
        var issue = new IssueSummary
        {
            Identifier = "7001",
            Title = "Issue with lost hub completion (Succeeded, no FinalLabel)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Succeeded, FinalLabel = null });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // Must swap to agent:state:done — not agent:state:error.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7001"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Succeeded work item with no FinalLabel must swap to agent:state:done");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Error,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:error must never be applied when the latest work item Succeeded");
    }

    /// <summary>
    /// When the Succeeded payload carries a valid FinalLabel (agent:next), the sweep must apply
    /// that label rather than falling back to agent:state:done.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestSucceededAndFinalLabel_SwapsToFinalLabel()
    {
        var issue = new IssueSummary
        {
            Identifier = "7002",
            Title = "Issue with lost hub completion (Succeeded, FinalLabel = agent:next)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Succeeded, FinalLabel = AgentLabels.Next });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7002"),
                AgentLabels.Next,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Succeeded with FinalLabel = agent:next must swap to agent:next");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Done,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:done must not be applied when FinalLabel already resolves to agent:next");
    }

    /// <summary>
    /// A valid SwapTargets override (agent:state:needs-refinement) must be honoured by the delegated
    /// resolver rather than falling back to agent:state:done.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestSucceededAndNeedsRefinementLabel_SwapsToNeedsRefinement()
    {
        var issue = new IssueSummary
        {
            Identifier = "7004",
            Title = "Issue with lost hub completion (Succeeded, FinalLabel = agent:state:needs-refinement)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Succeeded, FinalLabel = AgentLabels.NeedsRefinement });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7004"),
                AgentLabels.NeedsRefinement,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Succeeded with FinalLabel = agent:state:needs-refinement must swap to agent:state:needs-refinement");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Done,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:done must not be applied when FinalLabel resolves to agent:state:needs-refinement");
    }

    /// <summary>
    /// When the Succeeded payload carries agent:generated as FinalLabel, that label is not in
    /// SwapTargets, so the sweep must fall back to agent:state:done.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestSucceededAndGeneratedLabel_SwapsToDone()
    {
        var issue = new IssueSummary
        {
            Identifier = "7003",
            Title = "Issue with lost hub completion (Succeeded, FinalLabel = agent:generated)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Succeeded, FinalLabel = AgentLabels.Generated });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:generated is not in SwapTargets — fall back to agent:state:done.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7003"),
                AgentLabels.Done,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "agent:generated is not in SwapTargets — must fall back to agent:state:done");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Error,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:error must never be applied when the latest work item Succeeded");
    }

    /// <summary>
    /// When the orphan sweep encounters an issue whose latest work item is Cancelled (its
    /// label swap was lost), it must swap to agent:state:cancelled — not agent:state:error.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestCancelled_SwapsToCancelled()
    {
        var issue = new IssueSummary
        {
            Identifier = "7101",
            Title = "Issue with lost cancelled label swap",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Cancelled, FinalLabel = null });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7101"),
                AgentLabels.Cancelled,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Cancelled work item with no FinalLabel must swap to agent:state:cancelled");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Error,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:error must never be applied when the latest work item Cancelled");
    }

    /// <summary>
    /// When the Cancelled payload carries a valid FinalLabel (agent:next), the sweep must apply
    /// that label rather than falling back to agent:state:cancelled.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestCancelledAndFinalLabel_SwapsToFinalLabel()
    {
        var issue = new IssueSummary
        {
            Identifier = "7103",
            Title = "Issue with lost cancelled label swap (FinalLabel = agent:next)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Cancelled, FinalLabel = AgentLabels.Next });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7103"),
                AgentLabels.Next,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Cancelled with FinalLabel = agent:next must swap to agent:next");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Cancelled,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:cancelled must not be applied when FinalLabel already resolves to agent:next");
    }

    /// <summary>
    /// When the Cancelled payload carries agent:generated as FinalLabel, that label is not in
    /// SwapTargets, so the sweep must fall back to agent:state:cancelled.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestCancelledAndGeneratedLabel_SwapsToCancelled()
    {
        var issue = new IssueSummary
        {
            Identifier = "7104",
            Title = "Issue with lost cancelled label swap (FinalLabel = agent:generated)",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Cancelled, FinalLabel = AgentLabels.Generated });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // agent:generated is not in SwapTargets — fall back to agent:state:cancelled.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7104"),
                AgentLabels.Cancelled,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "agent:generated is not in SwapTargets — must fall back to agent:state:cancelled");

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                AgentLabels.Error,
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "agent:state:error must never be applied when the latest work item Cancelled");
    }

    /// <summary>
    /// A Failed latest work item must still be treated as genuinely orphaned and swapped to
    /// agent:state:error, not agent:state:cancelled.
    /// </summary>
    [Fact]
    public async Task Sweep_OrphanedIssueWithLatestFailed_StillSwapsToError()
    {
        var issue = new IssueSummary
        {
            Identifier = "7102",
            Title = "Issue with failed work item",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = WorkItemStatus.Failed });

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7102"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "Failed work item must still swap to agent:state:error");
    }

    /// <summary>
    /// The sweep logs one line for an orphaned issue: Warning when a completion got lost (Succeeded or
    /// Cancelled), Information otherwise. The level follows the status, not the label: a Succeeded run
    /// whose FinalLabel is agent:state:error still lost its completion. The swap fails here so that its
    /// warning shows the operation name.
    /// </summary>
    [Theory]
    [InlineData(WorkItemStatus.Succeeded, AgentLabels.Error, LogEventLevel.Warning, AgentLabels.Error)]
    [InlineData(WorkItemStatus.Cancelled, null, LogEventLevel.Warning, AgentLabels.Cancelled)]
    [InlineData(WorkItemStatus.Failed, null, LogEventLevel.Information, AgentLabels.Error)]
    [InlineData(null, null, LogEventLevel.Information, AgentLabels.Error)]
    public async Task Sweep_OrphanedIssue_LogsStatusAndLabelAtTheLevelOfTheOutcome(
        WorkItemStatus? status, string? finalLabel, LogEventLevel expectedLevel, string expectedLabel)
    {
        var issue = new IssueSummary
        {
            Identifier = "7201",
            Title = "Orphaned issue",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(status is null
                ? null
                : new WorkItemLatestOutcome { Status = status.Value, FinalLabel = finalLabel });
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider down"));

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        var labelEvents = sink.Events.Where(e => e.Properties.ContainsKey("Label")).ToList();
        var recovery = labelEvents.Should().ContainSingle(e => !e.Properties.ContainsKey("Context")).Subject;
        recovery.Level.Should().Be(expectedLevel);
        ((ScalarValue)recovery.Properties["Identifier"]).Value.Should().Be("7201");
        ((ScalarValue)recovery.Properties["ProviderId"]).Value.Should().Be("provider-1");
        ((ScalarValue)recovery.Properties["Status"]).Value.Should().Be(status);
        ((ScalarValue)recovery.Properties["Label"]).Value.Should().Be(expectedLabel);

        var swapFailure = labelEvents.Should().ContainSingle(e => e.Properties.ContainsKey("Context")).Subject;
        ((ScalarValue)swapFailure.Properties["Context"]).Value.Should()
            .Be("OrphanedLabelRecovery.TryRecoverSingleIssueAsync");
    }

    /// <summary>
    /// When GetLatestOutcomeAsync throws (API unreachable), the sweep must skip the issue
    /// rather than swapping to agent:state:error — fail-safe to avoid false positives.
    /// </summary>
    [Fact]
    public async Task Sweep_LatestOutcomeCheckThrows_DoesNotSwap()
    {
        var issue = new IssueSummary
        {
            Identifier = "7004",
            Title = "Issue whose latest-outcome check throws",
            Labels = [AgentLabels.InProgress]
        };

        WireProviders(BuildProvider(issue).Object, EmptyProvider().Object);

        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API unreachable"));

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        // GetLatestOutcomeAsync failure must not cause any swap at all.
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "latest-outcome API failure must not cause any label swap");
    }

    /// <summary>
    /// When the re-read of an issue's labels fails in the orphan pass, the sweep does not act on the list
    /// data: it logs a warning, leaves that issue and goes on with the next one.
    /// </summary>
    [Fact]
    public async Task Sweep_IssueReReadThrows_SkipsItWithAWarningAndRecoversTheNext()
    {
        var failing = new IssueSummary
        {
            Identifier = "7005",
            Title = "Issue whose re-read throws",
            Labels = [AgentLabels.InProgress]
        };
        var next = new IssueSummary
        {
            Identifier = "7006",
            Title = "Next orphaned issue",
            Labels = [AgentLabels.InProgress]
        };

        var provider = BuildProvider(next);
        provider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePageOf(failing, next));
        provider
            .Setup(p => p.GetIssueAsync(failing.Identifier, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("tracker unavailable"));
        WireProviders(provider.Object, EmptyProvider().Object);

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7005"),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "an issue whose labels cannot be read again must not be swapped");
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.Is<IssueIdentifier>(i => i.Value == "7006"),
                AgentLabels.Error,
                LabelTargetKind.Issue,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the sweep must go on with the next issue");
        var warning = sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Subject;
        ((ScalarValue)warning.Properties["Identifier"]).Value.Should().Be("7005");
        warning.Exception.Should().BeOfType<HttpRequestException>();
    }

    // ── Leader gate tests ────────────────────────────────────────────────

    [Fact]
    public async Task LeaderGate_WhenNotLeader_InitialSweepSkipped()
    {
        UseHostedServiceDefaults();

        // Arrange: gate says not-leader — even the initial sweep (after grace period) must be skipped.
        // This verifies the gate lives inside RecoverOrphanedLabelsAsync, not only in the timer loop.
        var mockGate = new Mock<ILeaderGate>();
        mockGate.SetupGet(g => g.IsLeader).Returns(false);
        mockGate.SetupGet(g => g.LeaderToken).Returns(CancellationToken.None);

        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "42",
            Title = "Orphaned issue",
            Labels = InProgressLabels
        });
        _mockRunService.Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>())).Returns(false);

        // Gate: the service loads the sweep interval (not leader-gated) right after the initial
        // sweep returns, so the initial sweep has deterministically finished when this fires.
        var initialSweepDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { OrphanedLabelSweepIntervalMinutes = 30 })
            .Callback(() => initialSweepDone.TrySetResult());

        using var service = CreateServiceWithGate(mockGate.Object);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(initialSweepDone.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        completed.Should().BeSameAs(initialSweepDone.Task, "the initial sweep must return after the grace period");

        // Assert: no swap — non-leader skips entirely
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(), It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "non-leader must not call SwapLabelAsync on the initial sweep");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaderGate_WhenLeader_SweepRuns()
    {
        UseHostedServiceDefaults();

        // Arrange: gate says is-leader — sweeps must execute normally.
        // Regression guard: verifies the gate check doesn't accidentally block leaders.
        var mockGate = new Mock<ILeaderGate>();
        mockGate.SetupGet(g => g.IsLeader).Returns(true);
        mockGate.SetupGet(g => g.LeaderToken).Returns(CancellationToken.None);

        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "42",
            Title = "Orphaned issue",
            Labels = InProgressLabels
        });
        _mockRunService.Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>())).Returns(false);

        var swapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "42", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => swapCalled.TrySetResult());

        using var service = CreateServiceWithGate(mockGate.Object);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(swapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        completed.Should().BeSameAs(swapCalled.Task, "leader must run the sweep and call SwapLabelAsync");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaderGate_WhenNull_SweepRunsUnconditionally()
    {
        UseHostedServiceDefaults();

        // Arrange: null gate (dev / single-replica) — sweep must run without any gate check.
        // The existing CreateServiceWithGate(null) already passes null, but this test makes the intent explicit.
        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");
        SetupIssueProvider("provider-1", new IssueSummary
        {
            Identifier = "42",
            Title = "Orphaned issue",
            Labels = InProgressLabels
        });
        _mockRunService.Setup(r => r.IsIssueBeingProcessed(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>())).Returns(false);

        var swapCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync("provider-1", "42", AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => swapCalled.TrySetResult());

        // Explicitly create with null gate
        using var service = CreateServiceWithGate(null);
        await service.StartAsync(_cts.Token);

        var completed = await Task.WhenAny(swapCalled.Task, Task.Delay(TimeSpan.FromSeconds(60)));

        completed.Should().BeSameAs(swapCalled.Task, "null gate must not suppress the sweep");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaderGate_WhenLeadershipLostMidSweep_SweepCancelled()
    {
        UseHostedServiceDefaults();

        // Arrange: leader starts a sweep; LeaderToken is cancelled mid-sweep (simulates leadership loss).
        // The in-flight sweep should be cancelled rather than completing on the former leader.
        using var leaderCts = new CancellationTokenSource();

        var mockGate = new Mock<ILeaderGate>();
        mockGate.SetupGet(g => g.IsLeader).Returns(true);
        mockGate.SetupGet(g => g.LeaderToken).Returns(() => leaderCts.Token);

        SetupTemplateWithProvider("provider-1");
        SetupProviderConfig("provider-1");

        // Issue provider blocks until leaderCts is cancelled — simulates slow API call mid-sweep
        var sweepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (int _, int _, IReadOnlyList<string>? _, CancellationToken ct) =>
            {
                sweepStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct); // blocks until leadership lost
                return new PagedResult<IssueSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false };
            });
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        using var service = CreateServiceWithGate(mockGate.Object);
        await service.StartAsync(_cts.Token);

        // Wait for sweep to reach the blocking API call
        var started = await Task.WhenAny(sweepStarted.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        started.Should().BeSameAs(sweepStarted.Task, "sweep should have started and reached the API call");

        // Cancel leadership — simulates losing the K8s lease
        await leaderCts.CancelAsync();

        // Give the service time to handle the cancellation
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        // Assert: no swap was ever called — the sweep was cancelled before completion
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(), It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "sweep cancelled by LeaderToken loss must not produce any label writes");

        _cts.Cancel();
        await service.StopAsync(CancellationToken.None);
    }

    // ── Sweep: pull request review label recovery ──────────────────────────

    [Fact]
    public async Task Sweep_PullRequestWithInProgressAndNoActiveReview_LatestSucceeded_GetsDone()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Done,
            "Succeeded review work item with no FinalLabel must swap the PR to agent:state:done");
    }

    [Fact]
    public async Task Sweep_PullRequestWithInProgressAndNoWorkItem_GetsError()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemLatestOutcome?)null);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Error,
            "a PR with no review work item must swap to agent:state:error");
    }

    [Fact]
    public async Task Sweep_PullRequestWithAnActiveReview_IsLeftAlone()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestListing(repoProvider);
        _mockWorkItemClient.Verify(
            w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the active-review check must run for the scanned PR");
        VerifyNoPullRequestSwap("a PR with an active review work item must be left alone");
    }

    [Fact]
    public async Task Sweep_RepositoryWithoutConfig_DoesNotCreateAProvider()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyRepositoryConfigLookup();
        _mockProviderFactory.Verify(
            f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()),
            Times.Never,
            "a repository provider without config must not be created");
        VerifyNoPullRequestSwap("a repository provider without config must not be scanned");
    }

    [Fact]
    public async Task Sweep_PullRequestWithInProgressAndDone_KeepsDone()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false,
            BuildPullRequest("77", [AgentLabels.InProgress, AgentLabels.Done])));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded, AgentLabels.Next);

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestListing(repoProvider);
        VerifyOnlySwapIsOnPullRequest("repo-1", "77", AgentLabels.Done);
        var kept = sink.Events.Should().ContainSingle(e => e.Properties.ContainsKey("Keep")).Subject;
        kept.Level.Should().Be(LogEventLevel.Information);
        ((ScalarValue)kept.Properties["Identifier"]).Value.Should().Be("77");
        ((ScalarValue)kept.Properties["ProviderId"]).Value.Should().Be("repo-1");
        ((ScalarValue)kept.Properties["Labels"]).Value.Should().Be($"{AgentLabels.InProgress}, {AgentLabels.Done}");
        ((ScalarValue)kept.Properties["Keep"]).Value.Should().Be(AgentLabels.Done);
    }

    [Fact]
    public async Task Sweep_PullRequestBeingProcessed_IsLeftAlone()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockRunService
            .Setup(r => r.IsIssueBeingProcessed(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1")))
            .Returns(true);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestListing(repoProvider);
        VerifyNoPullRequestSwap("a PR with an active in-memory review run must be left alone");
    }

    [Fact]
    public async Task Sweep_PullRequestRecentlyCompleted_IsLeftAlone()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockRunService
            .Setup(r => r.WasRecentlyCompleted(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1")))
            .Returns(true);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestListing(repoProvider);
        VerifyNoPullRequestSwap("a PR whose review completed recently must be left alone");
    }

    [Fact]
    public async Task Sweep_PullRequestWhereIsDistributedThrows_IsSkipped()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider(
            "repo-1",
            PullRequestPage(1, hasMore: false, BuildPullRequest("77"), BuildPullRequest("78")));
        SetupLatestOutcome("repo-1", "78", WorkItemStatus.Succeeded);
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient"));

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        VerifyNoPullRequestSwapFor("repo-1", "77", "a failed IsIssueDistributed check must not swap the failing PR");
        VerifyPullRequestSwap("repo-1", "78", AgentLabels.Done,
            "a failed IsIssueDistributed check must skip only the failing PR");
    }

    [Fact]
    public async Task Sweep_PullRequestWhereGetLatestOutcomeThrows_IsSkipped()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider(
            "repo-1",
            PullRequestPage(1, hasMore: false, BuildPullRequest("77"), BuildPullRequest("78")));
        SetupLatestOutcome("repo-1", "78", WorkItemStatus.Succeeded);
        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient"));

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
        VerifyNoPullRequestSwapFor("repo-1", "77", "a failed latest-outcome check must not swap the failing PR");
        VerifyPullRequestSwap("repo-1", "78", AgentLabels.Done,
            "a failed latest-outcome check must skip only the failing PR");
    }

    [Fact]
    public async Task Sweep_PullRequestWhereIsDistributedCancelled_PropagatesCancellation()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Sweep_PullRequestWhereGetLatestOutcomeCancelled_PropagatesCancellation()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var act = () => CreateService().SweepOnceForTestAsync(CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Sweep_PullRequestLatestSucceededWithFinalLabel_GetsFinalLabel()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded, AgentLabels.Next);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Next);
    }

    [Fact]
    public async Task Sweep_PullRequestLatestFailed_GetsError()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Failed, AgentLabels.Next);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Error,
            "a Failed review work item must swap the PR to agent:state:error");
    }

    [Fact]
    public async Task Sweep_PullRequestLatestCancelled_GetsCancelled()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Cancelled);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Cancelled,
            "a cancelled review is not an error");
    }

    [Fact]
    public async Task Sweep_PullRequestLatestCancelledWithFinalLabel_GetsFinalLabel()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Cancelled, AgentLabels.Next);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Next);
    }

    [Fact]
    public async Task Sweep_PullRequestsPaged_FiltersInProgressAndScansAllPages()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider(
            "repo-1",
            PullRequestPage(1, hasMore: true, BuildPullRequest("77")),
            PullRequestPage(2, hasMore: false, BuildPullRequest("78")));
        SetupLatestOutcomeAnyIdentifier("repo-1", WorkItemStatus.Succeeded);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        repoProvider.Verify(
            p => p.ListOpenPullRequestsAsync(
                1,
                100,
                It.Is<IReadOnlyList<string>?>(labels => labels != null && labels.Contains(AgentLabels.InProgress)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        repoProvider.Verify(
            p => p.ListOpenPullRequestsAsync(
                2,
                100,
                It.Is<IReadOnlyList<string>?>(labels => labels != null && labels.Contains(AgentLabels.InProgress)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Done);
        VerifyPullRequestSwap("repo-1", "78", AgentLabels.Done);
    }

    [Fact]
    public async Task Sweep_RepositoryConfigListWithoutMatch_DoesNotCreateAProvider()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryConfigs("other-repo");

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyRepositoryConfigLookup();
        _mockProviderFactory.Verify(
            f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()),
            Times.Never);
    }

    [Fact]
    public async Task Sweep_RepositoryProviderScanFailure_ContinuesWithOtherRepositories()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" },
                new() { Id = "t2", Name = "T2", IssueProviderId = "provider-1", RepoProviderId = "repo-2" }
            });
        SetupRepositoryConfigs("repo-1", "repo-2");
        _mockProviderFactory
            .Setup(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == "repo-1")))
            .Throws(new InvalidOperationException("repository provider unavailable"));
        WireRepositoryProvider("repo-2", PullRequestPage(1, hasMore: false, BuildPullRequest("88")));
        SetupLatestOutcome("repo-2", "88", WorkItemStatus.Succeeded);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-2", "88", AgentLabels.Done,
            "a failing repository scan must not block the remaining repositories");
    }

    [Fact]
    public async Task Sweep_DuplicateAndEmptyRepoProviderIds_ScansRepositoryOnce()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" },
                new() { Id = "t2", Name = "T2", IssueProviderId = "provider-1", RepoProviderId = "repo-1" },
                new() { Id = "t3", Name = "T3", IssueProviderId = "provider-1", RepoProviderId = "" }
            });
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcomeAnyIdentifier("repo-1", WorkItemStatus.Succeeded);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockConfigClient.Verify(
            c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockProviderFactory.Verify(
            f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()),
            Times.Once);
        VerifyPullRequestSwap("repo-1", "77", AgentLabels.Done);
    }

    [Fact]
    public async Task Sweep_PullRequestSwapFailure_ContinuesAndDoesNotCountFailure()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider(
            "repo-1",
            PullRequestPage(1, hasMore: false, BuildPullRequest("91"), BuildPullRequest("92")));
        SetupLatestOutcomeAnyIdentifier("repo-1", WorkItemStatus.Succeeded);
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.Is<IssueIdentifier>(i => i.Value == "91"),
                AgentLabels.Done,
                LabelTargetKind.PullRequest,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider down"));
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.Is<IssueIdentifier>(i => i.Value == "92"),
                AgentLabels.Done,
                LabelTargetKind.PullRequest,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        VerifyPullRequestSwap("repo-1", "92", AgentLabels.Done,
            "a failed PR swap must not block later PRs");
        var completionEvent = sink.Events
            .FirstOrDefault(e => e.MessageTemplate.Text.Contains("Orphaned label recovery complete"));
        completionEvent.Should().NotBeNull("the completion log must always be emitted");
        completionEvent!.Properties["Count"].ToString().Should().Be("1",
            "only the successful PR swap must increment recoveredCount");
    }

    // ── Sweep: pull requests with two status labels ──────────────────────

    /// <summary>
    /// agent:rework wins over every other label, else the final label that comes first by precedence. The
    /// latest work item gives agent:next here, so a swap to the outcome label would show.
    /// </summary>
    [Theory]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Done, AgentLabels.Rework }, AgentLabels.Rework)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Rework }, AgentLabels.Rework)]
    [InlineData(new[] { "Agent:State:In-Progress", "Agent:Rework" }, AgentLabels.Rework)]
    [InlineData(new[] { AgentLabels.InProgress, "Agent:State:Done" }, AgentLabels.Done)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Error }, AgentLabels.Error)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.NeedsRefinement }, AgentLabels.NeedsRefinement)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.WontDo }, AgentLabels.WontDo)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Cancelled }, AgentLabels.Cancelled)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Review }, AgentLabels.Review)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Cancelled, AgentLabels.Error }, AgentLabels.Error)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Next, AgentLabels.Done }, AgentLabels.Done)]
    public async Task Sweep_PullRequestWithTwoStatusLabels_KeepsReworkOrElseTheFinalLabel(
        string[] labels, string expected)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77", labels)));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded, AgentLabels.Next);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlySwapIsOnPullRequest("repo-1", "77", expected);
        VerifyLatestOutcomeReads("77", Times.Never());
    }

    /// <summary>A second label that is neither agent:rework nor final leaves the decision to the latest work item.</summary>
    [Theory]
    [InlineData(AgentLabels.Next)]
    [InlineData(AgentLabels.EpicApproved)]
    public async Task Sweep_PullRequestWithASecondLabelThatIsNotFinal_GetsTheOutcomeLabel(string secondLabel)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false,
            BuildPullRequest("77", [AgentLabels.InProgress, secondLabel])));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlySwapIsOnPullRequest("repo-1", "77", AgentLabels.Done);
        VerifyLatestOutcomeReads("77", Times.Once());
    }

    /// <summary>
    /// A run that starts on a finished pull request shows two status labels for a moment. The check for
    /// active work comes first, so the sweep does not take agent:state:in-progress from a live run.
    /// </summary>
    [Theory]
    [InlineData(AgentLabels.Done)]
    [InlineData(AgentLabels.Rework)]
    public async Task Sweep_PullRequestWithTwoStatusLabelsAndAnActiveRun_IsLeftAlone(string secondLabel)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false,
            BuildPullRequest("77", [AgentLabels.InProgress, secondLabel])));
        _mockWorkItemClient
            .Setup(w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        _mockWorkItemClient.Verify(
            w => w.IsIssueDistributedAsync(
                It.Is<IssueIdentifier>(i => i.Value == "77"),
                It.Is<ProviderConfigId>(p => p.Value == "repo-1"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        VerifyNoPullRequestSwap("a PR with an active run must keep both labels");
    }

    // ── Sweep: fresh read of a pull request's labels ─────────────────────

    /// <summary>
    /// The list may be stale: the label is chosen from the labels of the fresh read. The latest work item
    /// gives agent:next here.
    /// </summary>
    [Theory]
    [InlineData(new[] { AgentLabels.InProgress }, new[] { AgentLabels.InProgress, AgentLabels.Done }, AgentLabels.Done)]
    [InlineData(new[] { AgentLabels.InProgress, AgentLabels.Done }, new[] { AgentLabels.InProgress }, AgentLabels.Next)]
    public async Task Sweep_PullRequestLabelsChangedSinceTheListing_UsesTheCurrentLabels(
        string[] listed, string[] current, string expected)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider(
            "repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77", listed)));
        repoProvider
            .Setup(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPullRequest("77", current));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded, AgentLabels.Next);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlySwapIsOnPullRequest("repo-1", "77", expected);
    }

    /// <summary>A timeout of the provider, with the sweep not cancelled, is a failed read like any other.</summary>
    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task Sweep_PullRequestWhoseFreshReadThrows_IsSkippedWithAWarning(Type exceptionType)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupTwoPullRequests();
        repoProvider
            .Setup(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(exceptionType)!);

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlyTheSecondPullRequestIsSwapped(repoProvider);
        var warning = sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Subject;
        ((ScalarValue)warning.Properties["Identifier"]).Value.Should().Be("77");
        warning.Exception.Should().BeOfType(exceptionType);
    }

    [Fact]
    public async Task Sweep_PullRequestThatIsNoLongerOpen_IsSkipped()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupTwoPullRequests();
        repoProvider
            .Setup(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PullRequestSummary?)null);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlyTheSecondPullRequestIsSwapped(repoProvider);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(AgentLabels.Done)]
    [InlineData(AgentLabels.Rework)]
    public async Task Sweep_PullRequestThatNoLongerHasInProgress_IsSkipped(string? remainingLabel)
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupTwoPullRequests();
        repoProvider
            .Setup(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPullRequest("77", remainingLabel is null ? [] : [remainingLabel]));

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        VerifyOnlyTheSecondPullRequestIsSwapped(repoProvider);
    }

    [Fact]
    public async Task Sweep_CancelledDuringTheFreshRead_PropagatesCancellation()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        var repoProvider = SetupRepositoryProvider(
            "repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        var readToken = CancellationToken.None;
        repoProvider
            .Setup(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .Returns((int _, CancellationToken ct) =>
            {
                // Cancelled here, not before the sweep, so that the read is reached.
                readToken = ct;
                _cts.Cancel();
                return Task.FromException<PullRequestSummary?>(new OperationCanceledException(ct));
            });

        var act = () => CreateService().SweepOnceForTestAsync(_cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        repoProvider.Verify(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()), Times.Once);
        readToken.IsCancellationRequested.Should().BeTrue("the read must receive the sweep's token");
        VerifyNoPullRequestSwap("a cancelled sweep must not swap");
    }

    /// <summary>The warning for a lost completion is for issues only.</summary>
    [Fact]
    public async Task Sweep_PullRequestWhoseCompletionWasLost_LogsTheSwapAsInformation()
    {
        WireProviders(EmptyProvider().Object, EmptyProvider().Object);
        SetupRepositoryProvider("repo-1", PullRequestPage(1, hasMore: false, BuildPullRequest("77")));
        SetupLatestOutcome("repo-1", "77", WorkItemStatus.Succeeded);

        var (service, sink) = CreateServiceWithCapture();
        await service.SweepOnceForTestAsync(CancellationToken.None);

        var recovery = sink.Events.Should().ContainSingle(e => e.Properties.ContainsKey("Label")).Subject;
        recovery.Level.Should().Be(LogEventLevel.Information);
        ((ScalarValue)recovery.Properties["Label"]).Value.Should().Be(AgentLabels.Done);
    }

    // ── Sweep loop ───────────────────────────────────────────────────────

    /// <summary>The reads of a sweep that no catch inside the sweep surrounds.</summary>
    public enum SweepRead
    {
        Templates,
        Projects,
        RepositoryConfigs
    }

    [Theory]
    [InlineData(SweepRead.Templates, SweepInterruption.LeaseLost, 1)]   // the initial sweep
    [InlineData(SweepRead.Templates, SweepInterruption.CallTimeout, 1)]
    [InlineData(SweepRead.Projects, SweepInterruption.LeaseLost, 1)]
    [InlineData(SweepRead.Projects, SweepInterruption.CallTimeout, 1)]
    [InlineData(SweepRead.RepositoryConfigs, SweepInterruption.LeaseLost, 1)]
    [InlineData(SweepRead.RepositoryConfigs, SweepInterruption.CallTimeout, 1)]
    [InlineData(SweepRead.Templates, SweepInterruption.LeaseLost, 2)]   // a sweep started by the timer
    [InlineData(SweepRead.Templates, SweepInterruption.CallTimeout, 2)]
    public async Task SweepCancelledWhileHostRuns_KeepsRunningAndSweepsAgain(
        SweepRead read, SweepInterruption interruption, int interruptedSweep)
    {
        SetupIntervalConfig(30);
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(() => EmptyProvider().Object);

        var gate = new TermLeaderGate();
        var sweeps = new SemaphoreSlim(0);
        var reads = 0;
        Task<T> Read<T>(T result, CancellationToken ct)
        {
            sweeps.Release();
            return Interlocked.Increment(ref reads) == interruptedSweep
                ? gate.Interrupt<T>(interruption, ct)
                : Task.FromResult(result);
        }

        switch (read)
        {
            case SweepRead.Templates:
                _mockConfigClient.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
                    .Returns((CancellationToken ct) => Read<IReadOnlyList<PipelineJobTemplate>>(
                        [new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" }], ct));
                break;
            case SweepRead.Projects:
                _mockConfigClient.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()))
                    .Returns((CancellationToken ct) => Read<IReadOnlyList<PipelineProject>>([], ct));
                break;
            default:
                _mockConfigClient
                    .Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
                    .Returns((ProviderKind _, CancellationToken ct) => Read<IReadOnlyList<ProviderConfig>>([], ct));
                break;
        }

        var time = new RecordingTimeProvider();
        using var service = CreateLoopService(time, gate);
        // One tick for each sweep up to the one after the interrupted sweep.
        await time.StartAndTickAsync(service, sweeps, ticks: interruptedSweep);

        service.ExecuteTask!.IsCompleted.Should().BeFalse("only stopping the host ends the service");
        gate.LeaseLossCancelledCall.Should().Be(interruption == SweepInterruption.LeaseLost ? true : null,
            "the call's token must be linked to the leader token");
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SweepLoop_WithoutGracePeriod_WaitsSixtySeconds()
    {
        UseHostedServiceDefaults();
        var time = new RecordingTimeProvider();

        using var service = CreateLoopService(time, gracePeriod: TimeSpan.Zero);
        await service.StartAsync(CancellationToken.None);

        (await time.NextTimerAsync(service)).DueTime.Should().Be(TimeSpan.FromSeconds(60));
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(1, 5, 1)]
    [InlineData(5, 5, 0)]
    [InlineData(6, 6, 0)]
    public async Task SweepInterval_IsReadFromTheConfig_WithAMinimumOfFiveMinutes(
        int configuredMinutes, int expectedMinutes, int expectedWarnings)
    {
        UseHostedServiceDefaults();
        SetupIntervalConfig(configuredMinutes);
        var time = new RecordingTimeProvider();
        var log = new CaptureSink();

        using var service = CreateLoopService(time, logger: log.CreateLogger());
        await service.StartAsync(CancellationToken.None);

        (await time.PassGracePeriodAsync(service)).Should().Be(TimeSpan.FromMinutes(expectedMinutes));
        log.Events.Count(e => e.Level == LogEventLevel.Warning).Should().Be(expectedWarnings);
        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task SweepInterval_WhenTheConfigReadThrows_IsThirtyMinutes(Type exceptionType)
    {
        UseHostedServiceDefaults();
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(exceptionType)!);
        var time = new RecordingTimeProvider();
        var log = new CaptureSink();

        using var service = CreateLoopService(time, logger: log.CreateLogger());
        await service.StartAsync(CancellationToken.None);

        (await time.PassGracePeriodAsync(service)).Should().Be(TimeSpan.FromMinutes(30));
        // The read's own fallback, not the base class's last resort, which would also give 30 minutes.
        var warning = log.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Subject;
        warning.MessageTemplate.Text.Should().Contain("failed to load config");
        warning.Exception.Should().BeOfType(exceptionType);
        var set = log.Events.Should().ContainSingle(e => e.MessageTemplate.Text.Contains("sweep interval set to")).Subject;
        ((ScalarValue)set.Properties["Interval"]).Value.Should().Be(30);
        service.ExecuteTask!.IsCompleted.Should().BeFalse();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StoppingTheHost_DuringASweep_EndsTheServiceWithoutAFault()
    {
        UseHostedServiceDefaults();
        var sweepStarted = new CallSignal();
        // Outside the tracker passes: their broad catches log a warning when the host stops.
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                sweepStarted.Hit();
                await Task.Delay(Timeout.Infinite, ct);
                return [];
            });
        var log = new CaptureSink();

        using var service = CreateLoopService(
            TimeProvider.System, logger: log.CreateLogger(), gracePeriod: TimeSpan.FromMilliseconds(1));

        var stopping = await BackgroundServiceRunner.StopHostAtAsync(service, sweepStarted.Reached, log);

        ((ScalarValue)stopping.Properties["SweepName"]).Value.Should().Be("Orphaned label recovery");
        ((ScalarValue)stopping.Properties["SourceContext"]).Value.Should().Be(typeof(OrphanedLabelRecoveryService).FullName);
    }

    [Fact]
    public async Task StoppingTheHost_DuringTheIntervalRead_EndsTheServiceWithoutAFault()
    {
        UseHostedServiceDefaults();
        var readStarted = new CallSignal();
        _mockConfigClient
            .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                readStarted.Hit();
                await Task.Delay(Timeout.Infinite, ct);
                return new PipelineConfiguration();
            });
        var log = new CaptureSink();

        using var service = CreateLoopService(
            TimeProvider.System, logger: log.CreateLogger(), gracePeriod: TimeSpan.FromMilliseconds(1));

        await BackgroundServiceRunner.StopHostAtAsync(service, readStarted.Reached, log);
    }

    /// <summary>A timeout in one tracker must not stop the scan of the others: the broad catches absorb it.</summary>
    [Fact]
    public async Task Sweep_TrackerListTimesOut_ScansTheNextTracker()
    {
        _mockConfigClient
            .Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "T1", IssueProviderId = "provider-1", RepoProviderId = "repo-1" },
                new() { Id = "t2", Name = "T2", IssueProviderId = "provider-2", RepoProviderId = "repo-1" }
            });
        _mockConfigClient
            .Setup(c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "provider-1", "provider-2" }
                .Select(id => new ProviderConfig { Id = id, Kind = ProviderKind.Issue, DisplayName = id, ProviderType = "GitHub" })
                .ToList());

        var timingOut = EmptyProvider();
        timingOut
            .Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out"));
        var healthy = BuildProvider(new IssueSummary { Identifier = "42", Title = "Orphaned", Labels = InProgressLabels });
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "provider-1")))
            .Returns(timingOut.Object);
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.Is<ProviderConfig>(c => c.Id == "provider-2")))
            .Returns(healthy.Object);

        await CreateService().SweepOnceForTestAsync(CancellationToken.None);

        foreach (var provider in new[] { timingOut, healthy })
        {
            provider.Verify(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
        }

        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == "provider-2"), It.Is<IssueIdentifier>(i => i.Value == "42"),
                AgentLabels.Error, LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void SetupIntervalConfig(int minutes) => _mockConfigClient
        .Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
        .ReturnsAsync(new PipelineConfiguration { OrphanedLabelSweepIntervalMinutes = minutes });

    /// <summary>A service for the sweep loop tests, with the clock, gate and logger the test chooses.</summary>
    private OrphanedLabelRecoveryService CreateLoopService(
        TimeProvider time, ILeaderGate? leaderGate = null, ILogger? logger = null, TimeSpan? gracePeriod = null) => new(
        _mockRunService.Object,
        CreateScopeFactory(),
        _mockProviderFactory.Object,
        _mockLabelService.Object,
        leaderGate,
        logger ?? _mockLogger.Object,
        gracePeriod ?? TimeSpan.FromSeconds(1),
        time);

    // ── Helpers (capture logger) ──────────────────────────────────────────

    /// <summary>
    /// Creates a service backed by a real Serilog logger writing to a <see cref="CaptureSink"/>.
    /// Use when a test needs to assert on structured log properties (e.g. recoveredCount).
    /// </summary>
    private (OrphanedLabelRecoveryService Service, CaptureSink Sink) CreateServiceWithCapture()
    {
        var sink = new CaptureSink();

        var service = new OrphanedLabelRecoveryService(
            _mockRunService.Object,
            CreateScopeFactory(),
            _mockProviderFactory.Object,
            _mockLabelService.Object,
            leaderGate: null,
            sink.CreateLogger(),
            gracePeriod: TimeSpan.Zero);

        return (service, sink);
    }

    // ── Helpers (pull request recovery) ───────────────────────────────────

    private void SetupLatestOutcome(
        string repoProviderId, string identifier, WorkItemStatus status, string? finalLabel = null)
    {
        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.Is<IssueIdentifier>(i => i.Value == identifier),
                It.Is<ProviderConfigId>(p => p.Value == repoProviderId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = status, FinalLabel = finalLabel });
    }

    private void SetupLatestOutcomeAnyIdentifier(
        string repoProviderId, WorkItemStatus status, string? finalLabel = null)
    {
        _mockWorkItemClient
            .Setup(w => w.GetLatestOutcomeAsync(
                It.IsAny<IssueIdentifier>(),
                It.Is<ProviderConfigId>(p => p.Value == repoProviderId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemLatestOutcome { Status = status, FinalLabel = finalLabel });
    }

    private void VerifyPullRequestSwap(
        string repoProviderId, string identifier, string label, string because = "")
    {
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == repoProviderId),
                It.Is<IssueIdentifier>(i => i.Value == identifier),
                label,
                LabelTargetKind.PullRequest,
                It.IsAny<CancellationToken>()),
            Times.Once,
            because);
    }

    private void VerifyNoPullRequestSwapFor(
        string repoProviderId, string identifier, string because = "")
    {
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.Is<ProviderConfigId>(p => p.Value == repoProviderId),
                It.Is<IssueIdentifier>(i => i.Value == identifier),
                It.IsAny<string>(),
                LabelTargetKind.PullRequest,
                It.IsAny<CancellationToken>()),
            Times.Never,
            because);
    }

    private void VerifyNoPullRequestSwap(string because)
    {
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                LabelTargetKind.PullRequest,
                It.IsAny<CancellationToken>()),
            Times.Never,
            because);
    }

    /// <summary>The pull request gets <paramref name="label"/> in the one label swap of the whole sweep.</summary>
    private void VerifyOnlySwapIsOnPullRequest(string repoProviderId, string identifier, string label)
    {
        VerifyPullRequestSwap(repoProviderId, identifier, label);
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(),
                It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void VerifyLatestOutcomeReads(string identifier, Times times)
    {
        _mockWorkItemClient.Verify(
            w => w.GetLatestOutcomeAsync(
                It.Is<IssueIdentifier>(i => i.Value == identifier),
                It.IsAny<ProviderConfigId>(),
                It.IsAny<CancellationToken>()),
            times);
    }

    /// <summary>Pull requests 77 and 78 of repo-1, both with agent:state:in-progress and a Succeeded latest run.</summary>
    private Mock<IRepositoryProvider> SetupTwoPullRequests()
    {
        SetupLatestOutcomeAnyIdentifier("repo-1", WorkItemStatus.Succeeded);
        return SetupRepositoryProvider(
            "repo-1",
            PullRequestPage(1, hasMore: false, BuildPullRequest("77"), BuildPullRequest("78")));
    }

    private void VerifyOnlyTheSecondPullRequestIsSwapped(Mock<IRepositoryProvider> repoProvider)
    {
        repoProvider.Verify(p => p.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()), Times.Once);
        VerifyOnlySwapIsOnPullRequest("repo-1", "78", AgentLabels.Done);
    }

    private void VerifyRepositoryConfigLookup()
    {
        _mockConfigClient.Verify(
            c => c.GetProviderConfigsWithSecretsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static void VerifyPullRequestListing(Mock<IRepositoryProvider> repoProvider)
    {
        repoProvider.Verify(
            p => p.ListOpenPullRequestsAsync(
                1,
                100,
                It.Is<IReadOnlyList<string>?>(labels => labels != null && labels.Contains(AgentLabels.InProgress)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static PullRequestSummary BuildPullRequest(
        string identifier = "77", IReadOnlyList<string>? labels = null) => new()
        {
            Number = int.Parse(identifier, System.Globalization.CultureInfo.InvariantCulture),
            Identifier = identifier,
            Title = $"Pull request {identifier}",
            Description = "",
            Labels = labels ?? [AgentLabels.InProgress],
            BranchName = $"feature/pr-{identifier}",
            TargetBranch = "main",
            Url = $"https://example.test/pr/{identifier}",
            IsDraft = false
        };

    private static PagedResult<PullRequestSummary> PullRequestPage(
        int page, bool hasMore, params PullRequestSummary[] items) => new()
        {
            Items = items,
            Page = page,
            PageSize = 100,
            HasMore = hasMore
        };

    private static Mock<IRepositoryProvider> BuildRepositoryProvider(
        PagedResult<PullRequestSummary> firstPage,
        PagedResult<PullRequestSummary>? nextPage = null)
    {
        var mock = new Mock<IRepositoryProvider>();
        mock.Setup(p => p.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Returns((int page, int pageSize, IReadOnlyList<string>? labels, CancellationToken ct) =>
                Task.FromResult(page == 1 || nextPage is null ? firstPage : nextPage!));
        // The fresh read answers with the listed pull request; tests of the read itself set it up per number.
        mock.Setup(p => p.GetOpenPullRequestAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int number, CancellationToken _) => Task.FromResult(
                firstPage.Items.Concat(nextPage?.Items ?? []).FirstOrDefault(pr => pr.Number == number)));
        mock.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return mock;
    }

    private void SetupRepositoryConfigs(params string[] repoProviderIds)
    {
        _mockConfigClient
            .Setup(c => c.GetProviderConfigsWithSecretsAsync(
                ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoProviderIds
                .Select(id => new ProviderConfig
                {
                    Id = id,
                    Kind = ProviderKind.Repository,
                    DisplayName = $"Repo {id}",
                    ProviderType = "GitHub",
                    Settings = new Dictionary<string, string>()
                })
                .ToList());
    }

    private Mock<IRepositoryProvider> WireRepositoryProvider(
        string repoProviderId,
        PagedResult<PullRequestSummary> firstPage,
        PagedResult<PullRequestSummary>? nextPage = null)
    {
        var provider = BuildRepositoryProvider(firstPage, nextPage);
        _mockProviderFactory
            .Setup(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == repoProviderId)))
            .Returns(provider.Object);
        return provider;
    }

    private Mock<IRepositoryProvider> SetupRepositoryProvider(
        string repoProviderId,
        PagedResult<PullRequestSummary> firstPage,
        PagedResult<PullRequestSummary>? nextPage = null)
    {
        SetupRepositoryConfigs(repoProviderId);
        return WireRepositoryProvider(repoProviderId, firstPage, nextPage);
    }
}

/// <summary>
/// In-memory Serilog sink that captures all log events for test assertions.
/// Thread-safe via <see cref="ConcurrentQueue{T}"/>.
/// Used by <see cref="OrphanedLabelRecoveryServiceTests"/> to assert on structured
/// log property values (e.g. the recoveredCount in the sweep completion message).
/// </summary>
internal sealed class CaptureSink : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyCollection<LogEvent> Events => _events;

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    public ILogger CreateLogger() =>
        new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(this).CreateLogger();
}
