using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Acceptance criterion tests for issue #3026 — synchronous dispatch in
/// <see cref="ConsolidationService.TriggerAsync"/>.
/// Updated for issue #3028: TriggerAsync no longer persists to the ConsolidationRuns store.
/// <para>
/// These tests verify:
/// (A) A valid trigger creates exactly one <c>Pending</c> WorkItem via <c>IWorkDistributor</c>.
/// </para>
/// </summary>
public sealed class ConsolidationServiceSynchronousTriggerTests
{
    // ── Shared mocks ──────────────────────────────────────────────────────────
    private readonly Mock<IProjectStore> _mockProjectStore = new();
    private readonly Mock<IPipelineRunHistoryService> _mockRunHistory = new();
    private readonly Mock<IWorkDistributor> _mockWorkDistributor = new();

    // Template used across all tests
    private static readonly PipelineJobTemplate Template = new()
    {
        Id = "tmpl-sync-1",
        Name = "Sync Test Repo",
        IssueProviderId = "ip-sync",
        RepoProviderId = "rp-sync",
        BrainProviderId = "bp-sync",
        Enabled = true
    };

    public ConsolidationServiceSynchronousTriggerTests()
    {
        _mockRunHistory.Setup(x => x.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineRunSummary>());

        _mockProjectStore.Setup(x => x.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject>
            {
                new()
                {
                    Id = WellKnownIds.DefaultProjectId,
                    Name = "Default",
                    TemplateIds = new List<string> { Template.Id }
                }
            });
        _mockProjectStore.Setup(x => x.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { Template });
    }

    private ConsolidationService CreateSut(PipelineConfiguration? config = null, ILogger? logger = null)
    {
        var cfg = config ?? new PipelineConfiguration
        {
            WorkspaceBaseDirectory = Path.GetTempPath(),
            AgentTimeout = TimeSpan.FromMinutes(30)
        };

        return new ConsolidationService(new ConsolidationServiceDependencies(
            logger ?? new LoggerConfiguration().CreateLogger(),
            cfg,
            _mockProjectStore.Object,
            WorkDistributor: _mockWorkDistributor.Object));
    }

    // ── Test A: Valid trigger creates exactly one Pending WorkItem ────────────

    /// <summary>
    /// Acceptance criterion (issue #3026, Test A — updated for issue #3028):
    /// A valid trigger creates exactly one WorkItem via IWorkDistributor
    /// and returns a ConsolidationRun with Status = Pending.
    /// After issue #3028: TriggerAsync no longer persists to the ConsolidationRuns store.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_ValidTrigger_CreatesExactlyOnePendingWorkItem()
    {
        // Arrange: distributor returns success
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(Success: true, WorkItemId: "wi-acc-1", ErrorMessage: null));

        var sut = CreateSut();

        // Act
        var run = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        // Assert: run is created successfully
        run.Should().NotBeNull("TriggerAsync must return a ConsolidationTriggerResult on success");
        // Status (ConsolidationRunStatus) was removed in issue #3032 — success is implied by non-null return.
        // TODO [WARNING]: WorkItemId (populated from the mock DistributionResult) is not asserted here.
        // A re-trigger returning a ConsolidationTriggerResult with a null WorkItemId would still pass.
        // Add run!.WorkItemId.Should().NotBeNullOrEmpty() to confirm WorkItemId propagation is wired correctly.
        run!.Type.Should().Be(ConsolidationRunType.BrainConsolidation);
        // Spec 062: this host knows no connections, so the brain counts as shared and its review has no template.
        run.TemplateId.Should().BeNull();
        run.TemplateName.Should().Be(Template.BrainProviderId);
        run.RunId.Should().NotBeNullOrEmpty("each run must have a unique identifier");

        // Assert: IWorkDistributor.DistributeAsync was called exactly once
        _mockWorkDistributor.Verify(
            d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the WorkItem must be created via IWorkDistributor.DistributeAsync exactly once");

        // Assert: the request was correctly built for a consolidation job
        _mockWorkDistributor.Verify(
            d => d.DistributeAsync(
                It.Is<JobDistributionRequest>(r =>
                    r.TaskType == WorkItemTaskType.Consolidation &&
                    r.IssueProviderConfigId == ConsolidationConstants.ProviderConfigId &&
                    r.RepoProviderConfigId == Template.RepoProviderId &&
                    r.BrainProviderConfigId == Template.BrainProviderId &&
                    r.ConsolidationRunType == ConsolidationRunType.BrainConsolidation &&
                    r.ConsolidationTemplateId == null &&
                    r.ConsolidationTemplateName == Template.BrainProviderId),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the JobDistributionRequest must carry correct consolidation-specific fields");

        // Assert: IssueIdentifier uses the deterministic {type}:{templateId} format (issue #3027)
        _mockWorkDistributor.Verify(
            d => d.DistributeAsync(
                It.Is<JobDistributionRequest>(r =>
                    r.IssueIdentifier == $"{ConsolidationRunType.BrainConsolidation}:{Template.BrainProviderId}"),
                It.IsAny<CancellationToken>()),
            Times.Once,
            $"IssueIdentifier must be '{ConsolidationRunType.BrainConsolidation}:{Template.BrainProviderId}' for cross-replica dedup (issue #3027): one brain consolidation per brain");

        // Structural enforcement: IConsolidationRunStore is no longer a dependency of ConsolidationService
        // (removed in issue #3031), so store writes cannot occur regardless of trigger outcome.
    }

    // ── Additional edge cases ─────────────────────────────────────────────────

    /// <summary>
    /// Transient failure returns null. No store writes (issue #3028).
    /// </summary>
    [Fact]
    public async Task TriggerAsync_TransientFailure_CreatesNoRunAndAllowsRetrigger()
    {
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(
                Success: false,
                WorkItemId: null,
                ErrorMessage: "capacity limit reached"));

        var sut = CreateSut();

        var run = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        run.Should().BeNull("transient failure must not create a run");

        // Verify re-triggering can succeed
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(Success: true, WorkItemId: "wi-2", ErrorMessage: null));

        var retrigger = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        retrigger.Should().NotBeNull("after transient failure, re-trigger must succeed");
    }

    /// <summary>
    /// A duplicate trigger while a run is already Pending must be rejected.
    /// After issue #3027: dedup is API-layer — both triggers call DistributeAsync.
    /// The second trigger receives DistributionResult(Success=true, WorkItemId=null, AlreadyExists=true) which
    /// signals a 409 from the partial unique index. TriggerAsync maps this to null.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_DuplicateWhilePending_ReturnsNull()
    {
        _mockWorkDistributor
            .SetupSequence(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(Success: true, WorkItemId: "wi-dup-1", ErrorMessage: null, Queued: true))
            .ReturnsAsync(new DistributionResult(Success: true, WorkItemId: null, ErrorMessage: null, Queued: true, AlreadyExists: true));

        var sut = CreateSut();

        var first = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);
        first.Should().NotBeNull("first trigger must succeed");

        var second = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);
        second.Should().BeNull("duplicate trigger must be rejected (WorkItemId=null = 409)");

        _mockWorkDistributor.Verify(
            d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "both triggers call DistributeAsync; dedup is enforced by the API layer");
    }

    /// <summary>
    /// When IWorkDistributor.DistributeAsync throws an unexpected exception,
    /// TriggerAsync must catch it, log an error, and return null.
    /// This covers the catch (Exception ex) block at lines 303-309.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_WhenDistributorThrows_ReturnsNullAndDoesNotPropagate()
    {
        // Arrange: distributor throws an unexpected exception
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network timeout"));

        var sut = CreateSut();

        // Act: must not throw — exception is caught internally
        var act = async () => await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        await act.Should().NotThrowAsync(
            "TriggerAsync must swallow unexpected distributor exceptions and return null");

        // TODO [WARNING]: The second TriggerAsync call below is redundant — act.Should().NotThrowAsync()
        // already exercises the same code path (same mock, same sut state). The return-value assertion
        // cannot be inferred from NotThrowAsync alone (it discards the return value), so a second call
        // is used to capture it, but this invokes DistributeAsync a second time on the same always-
        // throwing mock with no state reset. The same behaviour is already covered more precisely by
        // TriggerAsync_WhenDistributeAsyncThrows_ReturnsNull in ConsolidationServiceTests. Consider
        // either calling act() and extracting the return value from the first invocation, or removing
        // this test in favour of the equivalent in ConsolidationServiceTests.
        var result = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        result.Should().BeNull(
            "when DistributeAsync throws, TriggerAsync must return null (not a ConsolidationRun)");
    }

    [Fact]
    public async Task TriggerAsync_TransientFailure_LogsWarning_AndNoError()
    {
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(Success: false, WorkItemId: null, ErrorMessage: "capacity limit reached"));

        var sink = new CapturingSink();
        var logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var sut = CreateSut(logger: logger);

        var run = await sut.TriggerAsync(
            ConsolidationRunType.BrainConsolidation,
            new TemplateId(Template.Id),
            CancellationToken.None);

        run.Should().BeNull();
        sink.Events.Should().NotContain(e => e.Level == LogEventLevel.Error);
        sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("transient dispatch failure"));
    }

    /// <summary>Spec 062: a refusal is not transient; triggering again changes nothing.</summary>
    [Fact]
    public async Task TriggerAsync_Refused_LogsTheReason_NotATransientFailure()
    {
        _mockWorkDistributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(false, null, "no longer in this project", Refused: true));
        var sink = new CapturingSink();
        var sut = CreateSut(logger: new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger());

        (await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(Template.Id), CancellationToken.None)).Should().BeNull();

        sink.Events.Where(e => e.Level == LogEventLevel.Warning).Should().ContainSingle()
            .Which.RenderMessage().Should().Contain("was refused").And.Contain("no longer in this project").And.NotContain("transient");
    }

    /// <summary>Serilog sink that captures log events for assertion.</summary>
    private sealed class CapturingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];
        public IReadOnlyList<LogEvent> Events => _events;
        public void Emit(LogEvent logEvent) => _events.Add(logEvent);
    }
}
