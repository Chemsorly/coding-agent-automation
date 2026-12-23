using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="FeedbackCategoryHistory"/>: which runs it asks for and which of their category labels
/// it returns.
/// </summary>
public class FeedbackCategoryHistoryTests
{
    [Fact]
    public async Task LoadAsync_AsksForTheNewestRunsWithFeedbackOfTheProject()
    {
        RunHistoryQuery? asked = null;
        var history = MakeHistory([], query => asked = query);

        await FeedbackCategoryHistory.LoadAsync(history.Object, "p-1", CancellationToken.None);

        asked.Should().NotBeNull();
        asked!.Page.Should().Be(1);
        asked.PageSize.Should().Be(50);
        asked.FeedbackOnly.Should().BeTrue();
        asked.ProjectId.Should().Be("p-1");
    }

    [Fact]
    public async Task LoadAsync_ReturnsDistinctLabelsNewestFirst_IgnoringCase()
    {
        var history = MakeHistory(
        [
            Run("Missing file context", "unclear criteria"),
            Run("missing file context", "Unclear Criteria"),
            Run("flaky tests", "missing component"),
        ]);

        var labels = await FeedbackCategoryHistory.LoadAsync(history.Object, "p-1", CancellationToken.None);

        labels.Harness.Should().Equal("Missing file context", "flaky tests");
        labels.Issue.Should().Equal("unclear criteria", "missing component");
    }

    [Fact]
    public async Task LoadAsync_LeavesOutLabelsThatAreNotPlain()
    {
        var atTheLimit = new string('a', FeedbackConstraints.MaxCategoryLength);
        var overTheLimit = new string('b', FeedbackConstraints.MaxCategoryLength + 1);
        var history = MakeHistory(
        [
            Run("line\nbreak", "# heading"),
            Run("a `tick`", "line\nbreak"),
            Run("# heading", "a `tick`"),
            Run(overTheLimit, overTheLimit),
            Run("   ", "   "),
            Run(null, null),
            Run("CI/CD timeout", "  padded issue label  "),
            Run(atTheLimit, "CI/CD timeout"),
        ]);

        var labels = await FeedbackCategoryHistory.LoadAsync(history.Object, "p-1", CancellationToken.None);

        labels.Harness.Should().Equal("CI/CD timeout", atTheLimit);
        labels.Issue.Should().Equal("padded issue label", "CI/CD timeout");
    }

    [Fact]
    public async Task LoadAsync_KeepsLabelsWithDigitsAndAllowedPunctuation()
    {
        var history = MakeHistory(
        [
            Run("e2e flaky-test_run"),
            Run("R&D, v1.2 'setup'"),
            Run("CI/CD timeout"),
        ]);

        var labels = await FeedbackCategoryHistory.LoadAsync(history.Object, "p-1", CancellationToken.None);

        labels.Harness.Should().Equal("e2e flaky-test_run", "R&D, v1.2 'setup'", "CI/CD timeout");
    }

    [Fact]
    public async Task LoadAsync_SkipsMissingFeedbackAndKeepsTheOtherLabels()
    {
        var cleanRun = Summary(new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback { Category = "clean run" },
            Issue = null
        });
        var runWithoutFeedback = Summary(null);
        var history = MakeHistory(
        [
            Run("first harness", "first issue"),
            cleanRun,
            runWithoutFeedback,
            Run("last harness", "last issue"),
        ]);

        var labels = await FeedbackCategoryHistory.LoadAsync(history.Object, "p-1", CancellationToken.None);

        labels.Harness.Should().Equal("first harness", "clean run", "last harness");
        labels.Issue.Should().Equal("first issue", "last issue");
    }

    private static Mock<IPipelineRunHistoryService> MakeHistory(
        IReadOnlyList<PipelineRunSummary> runs, Action<RunHistoryQuery>? onQuery = null)
    {
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((query, _) => onQuery?.Invoke(query))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = runs, Page = 1, PageSize = 50, HasMore = false });
        return history;
    }

    private static PipelineRunSummary Run(string? harnessCategory, string? issueCategory = null) => Summary(new RunFeedback
    {
        Outcome = FeedbackOutcome.Success,
        CollectedAtUtc = DateTime.UtcNow,
        Harness = new HarnessFeedback { Category = harnessCategory },
        Issue = new IssueFeedback { Category = issueCategory }
    });

    private static PipelineRunSummary Summary(RunFeedback? feedback) => new()
    {
        RunId = $"run-{Guid.NewGuid():N}",
        IssueIdentifier = "org/repo#1",
        IssueTitle = "Test Issue",
        FinalStep = PipelineStep.Completed,
        Feedback = feedback
    };
}
