using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// The handler of GET /api/export/runs.json over a mocked history service; no web host and no database.
/// </summary>
public sealed class RunExportTests
{
    private readonly Mock<IPipelineRunHistoryService> _history = new();

    [Fact]
    public async Task WithoutPaging_ExportsEveryPage_AndEachRunOnce()
    {
        SetupPages([Run("a"), Run("b")], [Run("b"), Run("c")]);

        var runs = await ExportAsync();

        runs.Select(r => r.RunId).Should().Equal("a", "b", "c");
        _history.Verify(h => h.GetRunHistoryAsync(1, 200, It.IsAny<CancellationToken>()), Times.Once);
        _history.Verify(h => h.GetRunHistoryAsync(2, 200, It.IsAny<CancellationToken>()), Times.Once);
        VerifyPageReads(Times.Exactly(2));
    }

    [Fact]
    public async Task FeedbackOnly_WithoutPaging_FindsFeedbackOnLaterPages()
    {
        SetupPages([Run("a"), Run("b")], [Run("c", hasFeedback: true)]);

        var runs = await ExportAsync(feedbackOnly: true);

        runs.Select(r => r.RunId).Should().Equal("c");
    }

    [Fact]
    public async Task WithoutPaging_ReadsOnPastTheSecondPage()
    {
        SetupPages([Run("a")], [Run("b")], [Run("c")]);

        var runs = await ExportAsync();

        runs.Select(r => r.RunId).Should().Equal("a", "b", "c");
        VerifyPageReads(Times.Exactly(3));
    }

    [Fact]
    public async Task WithoutPaging_WritesAPageBeforeTheNextOneIsRead()
    {
        SetupPages([Run("run-a"), Run("run-b")], [Run("run-c")]);
        var secondPage = new TaskCompletionSource<PagedResult<PipelineRunSummary>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _history.Setup(h => h.GetRunHistoryAsync(2, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(secondPage.Task);
        var context = NewContext();
        using var cts = new CancellationTokenSource();

        var export = PipelineRunEndpoints.ExportRunsJson(
            _history.Object, feedbackOnly: null, page: null, pageSize: null, cts.Token);

        // An export that reads the history before it answers would still wait for the second page here
        export.IsCompleted.Should().BeTrue();
        var result = await export;
        VerifyPageReads(Times.Never());

        var execution = result.ExecuteAsync(context);

        Body(context).Should().Contain("\"run-a\"").And.Contain("\"run-b\"").And.NotContain("\"run-c\"");
        execution.IsCompleted.Should().BeFalse();

        secondPage.SetResult(new PagedResult<PipelineRunSummary>
        {
            Items = [Run("run-c")],
            Page = 2,
            PageSize = 200,
            HasMore = false
        });
        await execution;

        Body(context).Should().Contain("\"run-c\"");
        _history.Verify(h => h.GetRunHistoryAsync(1, 200, cts.Token), Times.Once);
        _history.Verify(h => h.GetRunHistoryAsync(2, 200, cts.Token), Times.Once);
    }

    [Theory]
    [InlineData(2, null, 2, 50, new[] { "c" })]
    [InlineData(null, 2, 1, 2, new[] { "a", "b" })]
    public async Task Paged_ReadsOnlyTheRequestedPage(
        int? page, int? pageSize, int readPage, int readPageSize, string[] expected)
    {
        SetupPages([Run("a"), Run("b")], [Run("c")]);
        using var cts = new CancellationTokenSource();

        var runs = await ExportAsync(page: page, pageSize: pageSize, ct: cts.Token);

        runs.Select(r => r.RunId).Should().Equal(expected);
        _history.Verify(h => h.GetRunHistoryAsync(readPage, readPageSize, cts.Token), Times.Once);
        VerifyPageReads(Times.Once());
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(null, 1001)]
    public async Task Paged_OutOfRange_IsRefusedWithoutReading(int? page, int? pageSize)
    {
        var result = await PipelineRunEndpoints.ExportRunsJson(_history.Object, feedbackOnly: null, page, pageSize);

        result.Should().BeOfType<BadRequest<string>>();
        _history.VerifyNoOtherCalls();
    }

    private void SetupPages(params PipelineRunSummary[][] pages)
    {
        _history.Setup(h => h.GetRunHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int page, int pageSize, CancellationToken _) => new PagedResult<PipelineRunSummary>
            {
                Items = pages[page - 1],
                Page = page,
                PageSize = pageSize,
                HasMore = page < pages.Length
            });
        _history.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(pages[0]);
    }

    private void VerifyPageReads(Times times) => _history.Verify(
        h => h.GetRunHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), times);

    private async Task<List<PipelineRunSummary>> ExportAsync(
        bool? feedbackOnly = null, int? page = null, int? pageSize = null, CancellationToken ct = default)
    {
        var result = await PipelineRunEndpoints.ExportRunsJson(_history.Object, feedbackOnly, page, pageSize, ct);
        var context = NewContext();
        await result.ExecuteAsync(context);
        return JsonSerializer.Deserialize<List<PipelineRunSummary>>(Body(context), PipelineJsonOptions.Default)!;
    }

    private static DefaultHttpContext NewContext() => new()
    {
        RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        Response = { Body = new MemoryStream() }
    };

    private static string Body(HttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private static PipelineRunSummary Run(string runId, bool hasFeedback = false) => new()
    {
        RunId = runId,
        IssueIdentifier = new IssueIdentifier($"issue-{runId}"),
        IssueTitle = "Test run",
        FinalStep = PipelineStep.Completed,
        Feedback = hasFeedback
            ? new RunFeedback
            {
                Outcome = FeedbackOutcome.Success,
                CollectedAtUtc = DateTime.UtcNow,
                Harness = new HarnessFeedback()
            }
            : null
    };
}
