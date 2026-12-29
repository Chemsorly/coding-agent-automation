using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Tests for <see cref="TemplatePoller.PollReworkQueuesAsync"/>, and for how the review poll of
/// <see cref="TemplatePoller.PollTemplateQueuesAsync"/> leaves rework pull requests to it.
/// </summary>
public class TemplatePollerReworkTests
{
    private const int MaxPages = 3;

    private readonly Mock<Serilog.ILogger> _logger = new();
    private readonly ProviderCacheManager _cacheManager;
    private readonly TemplatePoller _poller;

    public TemplatePollerReworkTests()
    {
        _cacheManager = new ProviderCacheManager(new Mock<IProviderFactory>().Object, _logger.Object);
        _poller = new TemplatePoller(_cacheManager, _logger.Object);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static PipelineJobTemplate Template(
        string id = "t-1", string repoProviderId = "rp-1", bool implementation = true, bool review = true) =>
        new()
        {
            Id = id,
            Name = $"Template-{id}",
            IssueProviderId = "ip-1",
            RepoProviderId = repoProviderId,
            ImplementationEnabled = implementation,
            ReviewEnabled = review
        };

    private static PullRequestSummary Pr(int number, string[] labels, DateTime? createdAt = null) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = $"PR {number}",
        Description = "",
        Labels = labels,
        BranchName = $"feat/{number}",
        TargetBranch = "main",
        Url = $"https://example.com/pr/{number}",
        IsDraft = false,
        CreatedAt = createdAt
    };

    private static PagedResult<PullRequestSummary> Page(bool hasMore, params PullRequestSummary[] prs) =>
        new() { Items = prs, Page = 1, PageSize = 100, HasMore = hasMore };

    /// <summary>A repository that returns <paramref name="prs"/> for every label filter, as the E2E fake does.</summary>
    private Mock<IRepositoryProvider> SeedRepository(string repoProviderId, params PullRequestSummary[] prs)
    {
        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(hasMore: false, prs));
        _cacheManager.RepoProviders[repoProviderId] = repository.Object;
        return repository;
    }

    private Mock<IRepositoryProvider> SeedFailingRepository(string repoProviderId, Exception failure)
    {
        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _cacheManager.RepoProviders[repoProviderId] = repository.Object;
        return repository;
    }

    private Task<Dictionary<string, List<PullRequestSummary>>> PollRework(params PipelineJobTemplate[] templates) =>
        _poller.PollReworkQueuesAsync(templates, MaxPages, CancellationToken.None);

    private async Task<Dictionary<string, List<PullRequestSummary>>> PollReviews(PipelineJobTemplate template)
    {
        var (_, prQueues, _, _, _, _) = await _poller.PollTemplateQueuesAsync(
            [template], MaxPages, new ConcurrentDictionary<string, ConfigStatusSnapshot>(),
            _ => { }, _ => { }, () => { }, CancellationToken.None);
        return prQueues;
    }

    private static IEnumerable<int> Numbers(List<PullRequestSummary> queue) => queue.Select(pr => pr.Number);

    // ── Which pull requests are queued ────────────────────────────────────────

    [Theory]
    [InlineData("agent:state:done")]
    [InlineData("agent:state:error")]
    [InlineData("agent:state:cancelled")]
    public async Task ReworkPr_WithALeftoverResultLabel_IsQueued(string resultLabel)
    {
        SeedRepository("rp-1", Pr(1, ["agent:rework", resultLabel]));

        var queues = await PollRework(Template());

        Numbers(queues["t-1"]).Should().Equal(1);
    }

    [Theory]
    [InlineData("agent:state:in-progress")]
    [InlineData("Agent:State:In-Progress")]
    public async Task ReworkPr_ARunWorksOn_IsNotQueued(string inProgress)
    {
        SeedRepository("rp-1", Pr(1, ["agent:rework", inProgress]), Pr(2, ["agent:rework"]));

        var queues = await PollRework(Template());

        Numbers(queues["t-1"]).Should().Equal(2);
    }

    [Fact]
    public async Task PrWithoutTheLabel_ThatTheProviderReturnsAnyway_IsNotQueued()
    {
        SeedRepository("rp-1", Pr(1, ["agent:next"]), Pr(2, []), Pr(3, ["agent:rework"]));

        var queues = await PollRework(Template());

        Numbers(queues["t-1"]).Should().Equal(3);
    }

    [Fact]
    public async Task ReworkPrs_AreQueuedOldestFirst()
    {
        var day = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SeedRepository("rp-1",
            Pr(1, ["agent:rework"], day.AddDays(2)),
            Pr(2, ["agent:rework"], day),
            Pr(3, ["agent:rework"], day.AddDays(1)));

        var queues = await PollRework(Template());

        Numbers(queues["t-1"]).Should().Equal(2, 3, 1);
    }

    [Fact]
    public async Task Poll_AsksForTheReworkLabel_UpToTheMaximumNumberOfPages()
    {
        var requested = new List<(int Page, string Labels)>();
        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int page, int _, IReadOnlyList<string>? labels, CancellationToken _) =>
            {
                requested.Add((page, string.Join(",", labels ?? [])));
                return Page(hasMore: true, Pr(page, ["agent:rework"]));
            });
        _cacheManager.RepoProviders["rp-1"] = repository.Object;

        var queues = await PollRework(Template());

        requested.Should().Equal((1, "agent:rework"), (2, "agent:rework"), (3, "agent:rework"));
        Numbers(queues["t-1"]).Should().Equal(1, 2, 3);
    }

    // ── Which templates are polled ────────────────────────────────────────────

    [Fact]
    public async Task TemplateWithoutImplementation_IsNotPolled_AlsoWhenItReviews()
    {
        var repository = SeedRepository("rp-1", Pr(1, ["agent:rework"]));

        var queues = await PollRework(Template(implementation: false, review: true));

        queues.Should().BeEmpty();
        repository.Verify(r => r.ListOpenPullRequestsAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImplementationOnlyTemplate_IsPolled()
    {
        SeedRepository("rp-1", Pr(1, ["agent:rework"]));

        var queues = await PollRework(Template(implementation: true, review: false));

        Numbers(queues["t-1"]).Should().Equal(1);
    }

    [Fact]
    public async Task TemplateWithoutACachedRepositoryProvider_GetsNoEntry()
    {
        SeedRepository("rp-2", Pr(1, ["agent:rework"]));

        var queues = await PollRework(Template("t-1", "rp-missing"), Template("t-2", "rp-2"));

        queues.Keys.Should().Equal("t-2");
        _logger.Verify(l => l.Warning(
            "Template '{TemplateName}': repo provider '{RepoProviderId}' not found in cache, skipping PR rework polling",
            "Template-t-1", "rp-missing"), Times.Once);
    }

    // ── Failures ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(InvalidOperationException))]
    [InlineData(nameof(RateLimitExceededException))]
    // A provider's own request timeout: the loop is not cancelled
    [InlineData(nameof(TaskCanceledException))]
    public async Task FailedPoll_LeavesTheKeyOut_AndPollsTheNextTemplate(string failureType)
    {
        Exception failure = failureType switch
        {
            nameof(RateLimitExceededException) => new RateLimitExceededException(DateTimeOffset.UtcNow.AddMinutes(5)),
            nameof(TaskCanceledException) => new TaskCanceledException("timed out"),
            _ => new InvalidOperationException("boom")
        };
        SeedFailingRepository("rp-1", failure);
        SeedRepository("rp-2", Pr(2, ["agent:rework"]));

        var queues = await PollRework(Template("t-1", "rp-1"), Template("t-2", "rp-2"));

        queues.Keys.Should().Equal("t-2");
        Numbers(queues["t-2"]).Should().Equal(2);
        _logger.Verify(l => l.Warning(
            failure, "Template '{TemplateName}' PR rework polling failed: {Error}", "Template-t-1", failure.Message), Times.Once);
    }

    [Fact]
    public async Task CancellationOfTheLoop_IsRethrown()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        SeedFailingRepository("rp-1", new OperationCanceledException(cts.Token));

        var act = () => _poller.PollReworkQueuesAsync([Template()], MaxPages, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── A pull request with both labels ───────────────────────────────────────

    [Theory]
    [InlineData("agent:rework")]
    [InlineData("Agent:Rework")]
    public async Task PrWithBothLabels_OnAnImplementingTemplate_IsOnlyInTheReworkQueue(string rework)
    {
        SeedRepository("rp-1", Pr(1, ["agent:next", rework]), Pr(2, ["agent:next"]));
        var template = Template(implementation: true, review: true);

        var reworkQueues = await PollRework(template);
        var prQueues = await PollReviews(template);

        Numbers(reworkQueues["t-1"]).Should().Equal(1);
        Numbers(prQueues["t-1"]).Should().Equal(2);
    }

    [Fact]
    public async Task PrWithBothLabels_OnAReviewOnlyTemplate_IsOnlyInTheReviewQueue()
    {
        SeedRepository("rp-1", Pr(1, ["agent:next", "agent:rework"]), Pr(2, ["agent:next"]));
        var template = Template(implementation: false, review: true);

        var reworkQueues = await PollRework(template);
        var prQueues = await PollReviews(template);

        reworkQueues.Should().BeEmpty();
        Numbers(prQueues["t-1"]).Should().Equal(1, 2);
    }

    [Fact]
    public async Task PrWithBothLabels_IsNotReviewed_WhenAnyTemplateOfItsRepositoryImplements()
    {
        SeedRepository("rp-1", Pr(1, ["agent:next", "agent:rework"]), Pr(2, ["agent:next"]));
        SeedRepository("rp-2", Pr(1, ["agent:next", "agent:rework"]));

        // The review-only templates come first, so the scheduler would serve them before the implementing one.
        var (_, prQueues, _, _, _, _) = await _poller.PollTemplateQueuesAsync(
            [
                Template("t-1", implementation: false),
                Template("t-other", "rp-2", implementation: false),
                Template("t-2", review: false)
            ],
            MaxPages, new ConcurrentDictionary<string, ConfigStatusSnapshot>(),
            _ => { }, _ => { }, () => { }, CancellationToken.None);

        Numbers(prQueues["t-1"]).Should().Equal(2);
        // Nobody takes the rework of the other repository, so its pull request is still reviewed.
        Numbers(prQueues["t-other"]).Should().Equal(1);
    }
}
