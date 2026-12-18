using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

public sealed class ConsolidationRunHistoryContextTests
{
    private readonly Mock<IPipelineRunHistoryService> _history = new();

    private static PipelineRunSummary MakeSummary(string scopeKey, DateTimeOffset? completedAt = null) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = new IssueIdentifier(scopeKey),
        IssueTitle = scopeKey,
        FinalStep = PipelineStep.Completed,
        StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAtOffset = completedAt,
    };

    private static PagedResult<PipelineRunSummary> Page(
        int page, bool hasMore, params PipelineRunSummary[] items) => new()
        {
            Items = items.ToList().AsReadOnly(),
            Page = page,
            PageSize = ConsolidationRunHistoryContext.ConsolidationHistoryPageSize,
            HasMore = hasMore,
        };

    private static bool IsExpectedQuery(RunHistoryQuery q, int page) =>
        q.Page == page &&
        q.PageSize == ConsolidationRunHistoryContext.ConsolidationHistoryPageSize &&
        q.FinalStep == PipelineStep.Completed &&
        q.RunType == PipelineRunType.Consolidation;

    [Fact]
    public async Task GetLastSuccessfulRun_ScopeOnSecondPage_ReadsOnToIt()
    {
        var completedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => IsExpectedQuery(q, 1)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, true, MakeSummary("RefactoringDetection:t-other")));
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => IsExpectedQuery(q, 2)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(2, false, MakeSummary("RefactoringDetection:t-1", completedAt)));

        var result = await ConsolidationRunHistoryContext.GetLastSuccessfulRunAsync(
            _history.Object, new IssueIdentifier("RefactoringDetection:t-1"), CancellationToken.None);

        result.Should().Be(completedAt);
    }

    [Fact]
    public async Task GetLastSuccessfulRun_ScopeNowhere_ReturnsNullAfterTheLastPage()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => IsExpectedQuery(q, 1)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, false, MakeSummary("RefactoringDetection:t-other")));

        var result = await ConsolidationRunHistoryContext.GetLastSuccessfulRunAsync(
            _history.Object, new IssueIdentifier("RefactoringDetection:t-missing"), CancellationToken.None);

        result.Should().BeNull();
        _history.Verify(
            h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetLastSuccessfulRun_ScopeAbsentAcrossMaxPages_StopsAtThePageLimit()
    {
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == ConsolidationRunHistoryContext.ConsolidationHistoryPageSize
                    && q.FinalStep == PipelineStep.Completed
                    && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((RunHistoryQuery q, CancellationToken _) =>
                Page(q.Page, true, MakeSummary("RefactoringDetection:t-other")));

        var result = await ConsolidationRunHistoryContext.GetLastSuccessfulRunAsync(
            _history.Object, new IssueIdentifier("RefactoringDetection:t-missing"), CancellationToken.None);

        result.Should().BeNull();
        _history.Verify(
            h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Exactly(ConsolidationRunHistoryContext.ConsolidationHistoryMaxPages));
        _history.Verify(
            h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == ConsolidationRunHistoryContext.ConsolidationHistoryMaxPages + 1),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetLastSuccessfulRun_ScopeOnFirstPage_StopsThereAndKeepsItsTimestamp()
    {
        var newer = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var older = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => IsExpectedQuery(q, 1)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(1, true, MakeSummary("RefactoringDetection:t-1", newer)));
        _history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => IsExpectedQuery(q, 2)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(2, false, MakeSummary("RefactoringDetection:t-1", older)));

        var result = await ConsolidationRunHistoryContext.GetLastSuccessfulRunAsync(
            _history.Object, new IssueIdentifier("RefactoringDetection:t-1"), CancellationToken.None);

        result.Should().Be(newer);
        _history.Verify(
            h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == 2),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
