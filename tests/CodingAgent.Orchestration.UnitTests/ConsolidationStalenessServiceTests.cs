using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.Time.Testing;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.UnitTests;

/// <summary>
/// Unit tests for <see cref="ConsolidationStalenessService"/>.
/// </summary>
public sealed class ConsolidationStalenessServiceTests
{
    private readonly Mock<IPipelineRunHistoryService> _history = new(MockBehavior.Default);
    private readonly Mock<IProviderConfigStore> _providerConfigs = new(MockBehavior.Default);
    private readonly Mock<IProviderFactory> _providerFactory = new(MockBehavior.Default);
    private readonly Mock<ILogger> _logger = new(MockBehavior.Default);

    public ConsolidationStalenessServiceTests()
    {
        // ForContext<T> must return the mock logger itself so .Warning / .Error calls don't NRE.
        _logger.Setup(l => l.ForContext<ConsolidationStalenessService>()).Returns(_logger.Object);
        _logger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>())).Returns(_logger.Object);
    }

    private ConsolidationStalenessService CreateSut(TimeProvider? timeProvider = null) =>
        new(_history.Object, _providerConfigs.Object, _providerFactory.Object, _logger.Object, timeProvider);
    private static PipelineRunSummary MakeSummary(
        PipelineRunType runType = PipelineRunType.Implementation,
        PipelineStep finalStep = PipelineStep.Completed,
        bool brainUpdatesPushed = false,
        string? brainInboxFile = null,
        string? brainProviderConfigId = null,
        RunFeedback? feedback = null,
        string? issueIdentifier = "test-scope",
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        FailureReason? failureCategory = null) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            FailureCategory = failureCategory,
            IssueIdentifier = new IssueIdentifier(issueIdentifier ?? "test-scope"),
            IssueTitle = "Test Issue",
            FinalStep = finalStep,
            RunType = runType,
            BrainUpdatesPushed = brainUpdatesPushed,
            BrainInboxFile = brainInboxFile,
            BrainProviderConfigId = brainProviderConfigId,
            Feedback = feedback,
            StartedAtOffset = startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = completedAt ?? DateTimeOffset.UtcNow,
        };

    private static PagedResult<PipelineRunSummary> PageOf(IEnumerable<PipelineRunSummary>? items = null) =>
        new() { Items = (items ?? []).ToList().AsReadOnly(), Page = 1, PageSize = 500, HasMore = false };

    private static PagedResult<IssueSummary> IssuePageOf(IEnumerable<IssueSummary>? items = null) =>
        new() { Items = (items ?? []).ToList().AsReadOnly(), Page = 1, PageSize = 100, HasMore = false };

    // ── CountBrainRunsSinceLastConsolidationAsync ───────────────────────────

    [Fact]
    public async Task CountBrainRuns_CountsOnlyRunsThatPushedToThisBrain()
    {
        // Arrange: runs with inbox file for bp-1, a run for bp-2, and a consolidation run — only the
        // first two are non-consolidation runs with an inbox file for bp-1 (spec 054 8A.3).
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf()); // no previous consolidation success

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == null && q.RunType == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([
                // Runs with inbox file → count
                MakeSummary(brainUpdatesPushed: true, brainInboxFile: "inbox/run1.md", brainProviderConfigId: "bp-1"),
                MakeSummary(brainUpdatesPushed: true, brainInboxFile: "inbox/run2.md", brainProviderConfigId: "bp-1"),
                // Different brain → don't count
                MakeSummary(brainUpdatesPushed: true, brainInboxFile: "inbox/run3.md", brainProviderConfigId: "bp-2"),
                // Consolidation run → don't count
                MakeSummary(runType: PipelineRunType.Consolidation, brainUpdatesPushed: true, brainInboxFile: "inbox/run4.md", brainProviderConfigId: "bp-1"),
                // No inbox file → don't count
                MakeSummary(brainProviderConfigId: "bp-1"),
            ]));

        var sut = CreateSut();

        // Act
        var count = await sut.CountBrainRunsSinceLastConsolidationAsync("bp-1", CancellationToken.None);

        // Assert: only the 2 non-consolidation runs with an inbox file for bp-1
        count.Should().Be(2);
    }

    [Fact]
    public async Task CountBrainRuns_RunWithFailedInboxPush_IsNotCounted()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf()); // no previous consolidation success

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == null && q.RunType == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([
                MakeSummary(brainUpdatesPushed: true, brainInboxFile: "inbox/run1.md", brainProviderConfigId: "bp-1"),
                // A failed push keeps the file name, but nothing reached the brain
                MakeSummary(brainUpdatesPushed: false, brainInboxFile: "inbox/run2.md", brainProviderConfigId: "bp-1"),
            ]));

        var sut = CreateSut();
        var count = await sut.CountBrainRunsSinceLastConsolidationAsync("bp-1", CancellationToken.None);

        count.Should().Be(1);
    }

    [Fact]
    public async Task CountBrainRuns_PushedRunWithoutInboxFile_IsNotCounted()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf()); // no previous consolidation success

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == null && q.RunType == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([
                MakeSummary(brainUpdatesPushed: true, brainInboxFile: "inbox/run1.md", brainProviderConfigId: "bp-1"),
                // Runs of the first brain version pushed without an inbox file
                MakeSummary(brainUpdatesPushed: true, brainProviderConfigId: "bp-1"),
            ]));

        var sut = CreateSut();
        var count = await sut.CountBrainRunsSinceLastConsolidationAsync("bp-1", CancellationToken.None);

        count.Should().Be(1);
    }

    [Fact]
    public async Task CountBrainRuns_ExcludesConsolidationRuns()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf());

        // Only a consolidation run pushed to the brain — should not be counted
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == null && q.RunType == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([
                MakeSummary(runType: PipelineRunType.Consolidation, brainUpdatesPushed: true, brainProviderConfigId: "bp-1"),
            ]));

        var sut = CreateSut();
        var count = await sut.CountBrainRunsSinceLastConsolidationAsync("bp-1", CancellationToken.None);

        count.Should().Be(0);
    }

    // ── CountClosedIssuesSinceLastScanAsync ────────────────────────────────

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_IgnoresScanIssues()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var scanIssue = MakeIssueSummary(
            description: "Prefix\n\n" + RefactoringScanIssues.Footer);
        var normalIssue = MakeIssueSummary(description: "Normal issue description");

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(1, 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(IssuePageOf([scanIssue, normalIssue]));

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf());

        var sut = CreateSut();
        var count = await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        count.Should().Be(1, "scan issues are excluded; only the normal issue counts");
    }

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_ReadsEveryPage()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var page1 = new PagedResult<IssueSummary>
        {
            Items = Enumerable.Range(0, 100)
                .Select(_ => MakeIssueSummary(description: "Normal issue description"))
                .ToList()
                .AsReadOnly(),
            Page = 1,
            PageSize = 100,
            HasMore = true,
        };
        var page2 = new PagedResult<IssueSummary>
        {
            Items = Enumerable.Range(0, 5)
                .Select(_ => MakeIssueSummary(description: "Normal issue description"))
                .Append(MakeIssueSummary(description: "Prefix\n\n" + RefactoringScanIssues.Footer))
                .ToList()
                .AsReadOnly(),
            Page = 2,
            PageSize = 100,
            HasMore = false,
        };

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(1, 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page1);
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(2, 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page2);

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf());

        var sut = CreateSut();
        var count = await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        count.Should().Be(105, "closed issues are counted across every page and scan issues are excluded");
    }

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_StopsAfterTenPages()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(
                It.IsAny<int>(), 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since, CancellationToken _) =>
                new PagedResult<IssueSummary>
                {
                    Items = Enumerable.Range(0, 100)
                        .Select(_ => MakeIssueSummary(description: "Normal issue description"))
                        .ToList()
                        .AsReadOnly(),
                    Page = page,
                    PageSize = pageSize,
                    HasMore = true,
                });

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf());

        var sut = CreateSut();
        var count = await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        count.Should().Be(1_000);
        mockProvider.Verify(
            p => p.ListClosedIssuesAsync(
                It.IsAny<int>(), 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(10));
    }

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_EmptyPageWithHasMore_Stops()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var emptyPage = new PagedResult<IssueSummary>
        {
            Items = new List<IssueSummary>().AsReadOnly(),
            Page = 1,
            PageSize = 100,
            HasMore = true,
        };

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(1, 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyPage);

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf());

        var sut = CreateSut();
        var count = await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        count.Should().Be(0, "an empty page contributes no issues");
        mockProvider.Verify(
            p => p.ListClosedIssuesAsync(
                It.IsAny<int>(), 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_MissingIssueProviderConfig_ReturnsZero()
    {
        var template = MakeTemplate();

        _providerConfigs
            .Setup(s => s.GetProviderConfigByIdAsync(template.IssueProviderId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var sut = CreateSut();
        var count = await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        count.Should().Be(0);
    }

    [Fact]
    public async Task CountClosedIssuesSinceLastScan_NoLastScan_FallsBackTo30DayWindow()
    {
        var template = MakeTemplate();
        var fakeTime = new FakeTimeProvider();
        var now = new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);
        fakeTime.SetUtcNow(now);

        SetupProviderConfig(template.IssueProviderId);

        DateTime? capturedSince = null;
        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListClosedIssuesAsync(1, 100, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback<int, int, IReadOnlyList<string>?, DateTime?, CancellationToken>((_, _, _, since, _) =>
                capturedSince = since)
            .ReturnsAsync(IssuePageOf());

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.FinalStep == PipelineStep.Completed && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf()); // no previous scan

        var sut = CreateSut(fakeTime);
        await sut.CountClosedIssuesSinceLastScanAsync(template, CancellationToken.None);

        capturedSince.Should().NotBeNull();
        capturedSince!.Value.Should().BeCloseTo(now.AddDays(-30).UtcDateTime, TimeSpan.FromSeconds(1),
            "fallback window is 30 days before now");
    }

    // ── CountOpenScanIssuesAsync ───────────────────────────────────────────

    [Fact]
    public async Task CountOpenScanIssues_UnverifiedIssueWithFooter_IsNotCounted()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var byTheScan = MakeIssueSummary(description: "Prefix\n\n" + RefactoringScanIssues.Footer);
        var byAnOutsider = MakeIssueSummary(
            description: "Prefix\n\n" + RefactoringScanIssues.Footer, isAuthorVerified: false);

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(IssuePageOf([byTheScan, byAnOutsider]));

        var sut = CreateSut();
        var count = await sut.CountOpenScanIssuesAsync(template, CancellationToken.None);

        count.Should().Be(1, "an issue that carries the footer but was filed by an outsider is not a scan issue");
    }

    [Fact]
    public async Task CountOpenScanIssues_ScanIssueOnSecondPage_IsCounted()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var page1 = new PagedResult<IssueSummary>
        {
            Items = Enumerable.Range(0, 100)
                .Select(_ => MakeIssueSummary(description: "Normal issue description"))
                .ToList()
                .AsReadOnly(),
            Page = 1,
            PageSize = 100,
            HasMore = true,
        };
        var page2 = new PagedResult<IssueSummary>
        {
            Items = Enumerable.Range(0, 2)
                .Select(_ => MakeIssueSummary(description: "Prefix\n\n" + RefactoringScanIssues.Footer))
                .ToList()
                .AsReadOnly(),
            Page = 2,
            PageSize = 100,
            HasMore = false,
        };

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(page1);
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(2, 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(page2);

        var sut = CreateSut();
        var count = await sut.CountOpenScanIssuesAsync(template, CancellationToken.None);

        count.Should().Be(2, "scan issues on later pages are counted");
    }

    [Fact]
    public async Task CountOpenScanIssues_EmptyPageWithHasMore_Stops()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var emptyPage = new PagedResult<IssueSummary>
        {
            Items = new List<IssueSummary>().AsReadOnly(),
            Page = 1,
            PageSize = 100,
            HasMore = true,
        };

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyPage);

        var sut = CreateSut();
        var count = await sut.CountOpenScanIssuesAsync(template, CancellationToken.None);

        count.Should().Be(0, "an empty page contributes no issues");
        mockProvider.Verify(
            p => p.ListOpenIssuesAsync(
                It.IsAny<int>(), 100, It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CountOpenScanIssues_StopsAfterTenPages()
    {
        var template = MakeTemplate();

        SetupProviderConfig(template.IssueProviderId);

        var mockProvider = SetupIssueProvider();
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(
                It.IsAny<int>(), 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((int page, int pageSize, IReadOnlyList<string>? labels, CancellationToken _) =>
                new PagedResult<IssueSummary>
                {
                    Items = new List<IssueSummary>
                    {
                        MakeIssueSummary(description: "Prefix\n\n" + RefactoringScanIssues.Footer),
                    }.AsReadOnly(),
                    Page = page,
                    PageSize = pageSize,
                    HasMore = true,
                });

        var sut = CreateSut();
        var count = await sut.CountOpenScanIssuesAsync(template, CancellationToken.None);

        count.Should().Be(10);
        mockProvider.Verify(
            p => p.ListOpenIssuesAsync(
                It.IsAny<int>(), 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()),
            Times.Exactly(10));
    }

    // ── IsPausedAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task IsPaused_WhenTheLatestRunWasRequeuedForAPausedCredential_ShouldIgnoreIt_Spec056()
    {
        const string scopeKey = "BrainConsolidation:bp-1";
        var succeeded = MakeSummary(issueIdentifier: scopeKey, finalStep: PipelineStep.Completed,
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-20));
        var requeued = MakeSummary(issueIdentifier: scopeKey, finalStep: PipelineStep.Failed,
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-5), failureCategory: FailureReason.ProviderUnavailable);
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([succeeded, requeued]));

        var paused = await CreateSut().IsPausedAsync(scopeKey, CancellationToken.None);

        paused.Should().BeFalse("a requeue for a paused credential does not pause automatic consolidation");
    }

    [Fact]
    public async Task IsPaused_LatestRunFailed_ReturnsTrue()
    {
        const string scopeKey = "BrainConsolidation:bp-1";
        var failedRun = MakeSummary(
            issueIdentifier: scopeKey,
            finalStep: PipelineStep.Failed,
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([failedRun]));

        var sut = CreateSut();
        var paused = await sut.IsPausedAsync(scopeKey, CancellationToken.None);

        paused.Should().BeTrue();
    }

    [Fact]
    public async Task IsPaused_LatestRunSucceededAfterAFailure_ReturnsFalse()
    {
        const string scopeKey = "BrainConsolidation:bp-1";
        var earlierFailed = MakeSummary(
            issueIdentifier: scopeKey,
            finalStep: PipelineStep.Failed,
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-20));
        var laterSucceeded = MakeSummary(
            issueIdentifier: scopeKey,
            finalStep: PipelineStep.Completed,
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf([earlierFailed, laterSucceeded]));

        var sut = CreateSut();
        var paused = await sut.IsPausedAsync(scopeKey, CancellationToken.None);

        paused.Should().BeFalse("the latest run succeeded; a failed earlier run does not override");
    }

    [Fact]
    public async Task IsPaused_NoRunsForScope_ReturnsFalse()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf()); // no runs at all

        var sut = CreateSut();
        var paused = await sut.IsPausedAsync("BrainConsolidation:bp-x", CancellationToken.None);

        paused.Should().BeFalse();
    }

    [Fact]
    public async Task IsPaused_FailureOnSecondPage_StaysPaused()
    {
        const string scopeKey = "BrainConsolidation:bp-1";
        var page1 = new PagedResult<PipelineRunSummary>
        {
            Items = new List<PipelineRunSummary>
            {
                MakeSummary(issueIdentifier: "BrainConsolidation:bp-other", finalStep: PipelineStep.Completed),
                MakeSummary(issueIdentifier: "BrainConsolidation:bp-other", finalStep: PipelineStep.Completed),
                MakeSummary(issueIdentifier: "BrainConsolidation:bp-other", finalStep: PipelineStep.Completed),
            }.AsReadOnly(),
            Page = 1,
            PageSize = ConsolidationRunHistoryContext.ConsolidationHistoryPageSize,
            HasMore = true,
        };
        var page2 = new PagedResult<PipelineRunSummary>
        {
            Items = new List<PipelineRunSummary>
            {
                MakeSummary(issueIdentifier: scopeKey, finalStep: PipelineStep.Failed),
            }.AsReadOnly(),
            Page = 2,
            PageSize = ConsolidationRunHistoryContext.ConsolidationHistoryPageSize,
            HasMore = false,
        };

        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == 1 && q.PageSize == ConsolidationRunHistoryContext.ConsolidationHistoryPageSize
                    && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(page1);
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == 2 && q.PageSize == ConsolidationRunHistoryContext.ConsolidationHistoryPageSize
                    && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(page2);

        var paused = await CreateSut().IsPausedAsync(scopeKey, CancellationToken.None);

        paused.Should().BeTrue();
    }

    [Fact]
    public async Task IsPaused_ScopeAbsentAcrossMaxPages_StopsAtThePageLimit()
    {
        const string scopeKey = "BrainConsolidation:bp-1";
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == ConsolidationRunHistoryContext.ConsolidationHistoryPageSize
                    && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((RunHistoryQuery q, CancellationToken _) => new PagedResult<PipelineRunSummary>
            {
                Items = new List<PipelineRunSummary>
                {
                    MakeSummary(issueIdentifier: "BrainConsolidation:bp-other", finalStep: PipelineStep.Completed),
                }.AsReadOnly(),
                Page = q.Page,
                PageSize = ConsolidationRunHistoryContext.ConsolidationHistoryPageSize,
                HasMore = true,
            });

        var paused = await CreateSut().IsPausedAsync(scopeKey, CancellationToken.None);

        paused.Should().BeFalse();
        _history.Verify(
            h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Exactly(ConsolidationRunHistoryContext.ConsolidationHistoryMaxPages));
        _history.Verify(
            h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == ConsolidationRunHistoryContext.ConsolidationHistoryMaxPages + 1),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Helpers ────────────────────────────────────────────────────────────
    // NOTE [WARNING]: CountOpenScanIssuesAsync still has no direct unit test for the
    // null provider config early-return path. The method shares the provider-lookup
    // pattern with CountClosedIssuesSinceLastScanAsync but filters for
    // IsScanIssue == true (not false). The new pagination tests cover (a) scan issues
    // are counted and (b) non-scan issues are excluded, but (c) null provider config
    // returns 0 would not be caught because AutoConsolidationServiceTests mocks the
    // method rather than exercising the real implementation. Add a direct test for (c).

    private static PipelineJobTemplate MakeTemplate() => new()
    {
        Id = "tmpl-stale-1",
        Name = "Stale Test Repo",
        IssueProviderId = "ip-stale",
        RepoProviderId = "rp-stale",
        Enabled = true,
    };

    private static IssueSummary MakeIssueSummary(string? description = null, bool isAuthorVerified = true) => new()
    {
        Identifier = "42",
        Title = "Some Issue",
        Labels = [],
        Description = description,
        IsAuthorVerified = isAuthorVerified,
    };

    private void SetupProviderConfig(string configId)
    {
        var config = new ProviderConfig { Id = configId, Kind = ProviderKind.Issue, DisplayName = "Test Provider", ProviderType = "github" };
        _providerConfigs
            .Setup(s => s.GetProviderConfigByIdAsync(configId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
    }

    private Mock<IIssueProvider> SetupIssueProvider()
    {
        var mockProvider = new Mock<IIssueProvider>(MockBehavior.Default);
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        // Default empty results for open issues (overridden per-test when needed)
        mockProvider
            .Setup(p => p.ListOpenIssuesAsync(1, 100, (IReadOnlyList<string>?)null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(IssuePageOf());
        _providerFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockProvider.Object);
        return mockProvider;
    }
}
