using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Serilog;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Integration tests for the housekeeping poll cycle additions (spec 040, task 7.5).
///
/// Key design note: the housekeeping fetch uses NO label filter (passes null) because
/// agent:state:done is applied to the GitHub *issue*, not the PR. PRs are identified as
/// agent-created by their branch name prefix (PipelineConstants.BranchPrefix = "feature/auto-").
/// </summary>
public class HousekeepingPollCycleIntegrationTests
{
    private const string RepoProviderId = "rp-hk";

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static (TemplatePoller Poller,
                    Mock<IRepositoryProvider> RepoProviderMock,
                    Mock<IHousekeepingService> HousekeepingMock)
        CreatePoller(bool supportsUpdate = true, IReadOnlyList<PullRequestSummary>? returnedPrs = null, bool preservesHistory = true)
    {
        var repoProviderMock = new Mock<IRepositoryProvider>();
        repoProviderMock.Setup(r => r.SupportsServerSideBranchUpdate).Returns(supportsUpdate);
        repoProviderMock.Setup(r => r.BranchUpdatePreservesHistory).Returns(preservesHistory);

        // The fetch uses null labels (fetch all open PRs), then filters client-side by branch prefix
        repoProviderMock.Setup(r => r.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(),
                It.Is<IReadOnlyList<string>?>(l => l == null),  // ← null label filter
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PullRequestSummary>
            {
                Items = (returnedPrs ?? []).ToList().AsReadOnly(),
                Page = 1,
                PageSize = 100,
                HasMore = false
            });

        var mockFactory = new Mock<IProviderFactory>();
        var logger = Mock.Of<Serilog.ILogger>();
        var cacheManager = new ProviderCacheManager(mockFactory.Object, logger);
        cacheManager.RepoProviders[RepoProviderId] = repoProviderMock.Object;

        var housekeepingMock = new Mock<IHousekeepingService>();
        housekeepingMock.Setup(s => s.ExecuteAsync(It.IsAny<HousekeepingRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var poller = new TemplatePoller(cacheManager, logger);
        return (poller, repoProviderMock, housekeepingMock);
    }

    private static PipelineJobTemplate MakeTemplate(
        bool housekeepingEnabled = true,
        bool reviewEnabled = false,
        int? concurrencyLimit = null) =>
        new()
        {
            Id = "t-hk",
            Name = "Housekeeping Template",
            IssueProviderId = "ip-1",
            RepoProviderId = RepoProviderId,
            Enabled = true,
            ReviewEnabled = reviewEnabled,
            HousekeepingEnabled = housekeepingEnabled,
            HousekeepingConcurrencyLimit = concurrencyLimit
        };

    private static PullRequestSummary MakePr(
        int number, string branch, bool hasAutoMerge = false, bool isDraft = false, bool isFromFork = false) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = $"PR #{number}",
        Description = string.Empty,
        Labels = Array.Empty<string>(),
        BranchName = branch,
        TargetBranch = "main",
        Url = $"https://example.com/pr/{number}",
        IsDraft = isDraft,
        HasAutoMerge = hasAutoMerge,
        IsFromFork = isFromFork
    };

    private static (ConcurrentDictionary<string, ConfigStatusSnapshot> Statuses,
                    Action<int> ReportIdx,
                    Action<string> ReportStatus,
                    Action NotifyChange)
        MakeCallbacks()
    {
        var statuses = new ConcurrentDictionary<string, ConfigStatusSnapshot>();
        return (statuses, _ => { }, _ => { }, () => { });
    }

    // ── HousekeepingEnabled = false → fetch NOT called ────────────────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_HousekeepingDisabled_DoesNotFetchPrs()
    {
        var (poller, repoProviderMock, _) = CreatePoller();
        var template = MakeTemplate(housekeepingEnabled: false);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        // Fetch should not be called at all when housekeeping is disabled
        repoProviderMock.Verify(r => r.ListOpenPullRequestsAsync(
            It.IsAny<int>(), It.IsAny<int>(),
            It.Is<IReadOnlyList<string>?>(l => l == null),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── SupportsServerSideBranchUpdate = false → fetch NOT called ─────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_ProviderNotSupported_DoesNotFetchPrs()
    {
        var (poller, repoProviderMock, _) = CreatePoller(supportsUpdate: false);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        repoProviderMock.Verify(r => r.ListOpenPullRequestsAsync(
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── ReviewEnabled = false, HousekeepingEnabled = true → fetch IS called ──

    [Fact]
    public async Task PollTemplateQueuesAsync_ReviewDisabledButHousekeepingEnabled_FetchesPrs()
    {
        var (poller, repoProviderMock, _) = CreatePoller();
        var template = MakeTemplate(housekeepingEnabled: true, reviewEnabled: false);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        // Fetch must be called with null labels (fetch all open PRs, filter by branch prefix client-side)
        repoProviderMock.Verify(r => r.ListOpenPullRequestsAsync(
            It.IsAny<int>(), It.IsAny<int>(),
            It.Is<IReadOnlyList<string>?>(l => l == null),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    // ── Branch prefix filter: only agent PRs in agentDonePrQueues ─────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_FiltersToAgentBranchPrefix()
    {
        // One agent PR, one human PR
        var agentPr = MakePr(10, $"{PipelineConstants.BranchPrefix}123-fix-login");
        var humanPr = MakePr(20, "feature/human-work");
        var (poller, _, _) = CreatePoller(returnedPrs: [agentPr, humanPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().ContainSingle()
            .Which.BranchName.Should().Be(agentPr.BranchName,
                "only agent-created PRs (branch prefix 'feature/auto-') should be included");
    }

    // ── Fork PRs: never agent PRs, whatever the branch is called ─────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollTemplateQueuesAsync_ForkPrWithAgentBranchPrefix_IsDropped(bool hasAutoMerge)
    {
        var ownPr = MakePr(10, $"{PipelineConstants.BranchPrefix}123-fix-login");
        var forkPr = MakePr(11, $"{PipelineConstants.BranchPrefix}123-fix-login", hasAutoMerge: hasAutoMerge, isFromFork: true);
        var (poller, _, _) = CreatePoller(preservesHistory: true, returnedPrs: [ownPr, forkPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().ContainSingle()
            .Which.Number.Should().Be(10,
                "a fork chose its branch name, so its PR is neither an agent PR nor, carrying the agent prefix, a human one");
    }

    [Fact]
    public async Task PollTemplateQueuesAsync_ForkPrWithoutAgentBranchPrefix_WithAutoMerge_IsKeptAsHumanPr()
    {
        var forkPr = MakePr(20, "feature/human", hasAutoMerge: true, isFromFork: true);
        var (poller, _, _) = CreatePoller(preservesHistory: true, returnedPrs: [forkPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().ContainSingle()
            .Which.Number.Should().Be(20, "a human PR with auto-merge keeps its branch updates, fork or not");
    }

    // ── agentDonePrQueues is returned as 4th tuple element ────────────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_ReturnsAgentDonePrQueues_AsFourthTupleElement()
    {
        var (poller, _, _) = CreatePoller();
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues.Should().ContainKey("t-hk");
    }

    // ── HousekeepingEnabled = false → agentDonePrQueues is empty ─────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_HousekeepingDisabled_AgentDonePrQueuesIsEmpty()
    {
        var (poller, _, _) = CreatePoller();
        var template = MakeTemplate(housekeepingEnabled: false);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues.Should().ContainKey("t-hk");
        agentDonePrQueues["t-hk"].Should().BeEmpty();
    }

    // ── Polling failure → agentDonePrTruncated is set to true ────────────────

    /// <summary>
    /// When <c>ListOpenPullRequestsAsync</c> throws during <c>PollAgentDonePrQueueAsync</c>,
    /// <c>agentDonePrTruncated</c> must be set to <c>true</c> so that
    /// <see cref="StaleBranchCleaner"/> skips the cleanup cycle rather than treating the
    /// resulting empty PR list as a complete (non-truncated) authoritative set and deleting
    /// every agent branch whose issue has a terminal label.
    ///
    /// This replaces the safety guarantee previously provided by
    /// <c>FetchAllOpenAgentPrBranchesAsync</c>'s own throw path in <c>StaleBranchCleaner</c>,
    /// which skipped cleanup when the independent PR scan failed.
    /// </summary>
    [Fact]
    public async Task PollTemplateQueuesAsync_FetchPrsFails_AgentDonePrTruncatedIsTrue()
    {
        // Arrange: provider throws a transient error when listing open PRs
        var repoProviderMock = new Mock<IRepositoryProvider>();
        repoProviderMock.Setup(r => r.SupportsServerSideBranchUpdate).Returns(true);
        repoProviderMock.Setup(r => r.ListOpenPullRequestsAsync(
                It.IsAny<int>(), It.IsAny<int>(),
                It.Is<IReadOnlyList<string>?>(l => l == null),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("503 Service Unavailable"));

        var mockFactory = new Mock<IProviderFactory>();
        var logger = Mock.Of<Serilog.ILogger>();
        var cacheManager = new ProviderCacheManager(mockFactory.Object, logger);
        cacheManager.RepoProviders[RepoProviderId] = repoProviderMock.Object;

        var poller = new TemplatePoller(cacheManager, logger);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        // Act
        var (_, _, _, agentDonePrQueues, agentDonePrTruncated, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        // Assert: the poll must not throw (failure is swallowed with a Warning)
        // and agentDonePrTruncated must be true so StaleBranchCleaner skips cleanup
        agentDonePrQueues["t-hk"].Should().BeEmpty(
            "no PRs were fetched because the provider threw");
        agentDonePrTruncated["t-hk"].Should().BeTrue(
            "a polling failure is equivalent to a truncated result — StaleBranchCleaner must skip " +
            "cleanup rather than treating the empty list as a complete authoritative set");
    }

    /// <summary>
    /// The issue poll runs before the pull request poll. When it fails, the open pull requests are unknown,
    /// so a branch whose pull request is still open must survive the cleanup of the same cycle.
    /// </summary>
    [Theory]
    [InlineData("server error")]
    [InlineData("sign-in error")]
    [InlineData("rate limit")]
    public async Task WhenTheIssuePollFails_ShouldNotDeleteTheBranchOfAnOpenPullRequest(string kind)
    {
        Exception failure = kind switch
        {
            "sign-in error" => new HttpRequestException("Unauthorized", null, System.Net.HttpStatusCode.Unauthorized),
            "rate limit" => new RateLimitExceededException(DateTimeOffset.UtcNow.AddMinutes(30)),
            _ => new HttpRequestException("No server is currently available to service your request.")
        };
        const string branch = PipelineConstants.BranchPrefix + "42-fix-something";
        var issueProviderMock = new Mock<IIssueProvider>();
        issueProviderMock.Setup(i => i.ListOpenIssuesAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        issueProviderMock.Setup(i => i.GetIssueAsync(new IssueIdentifier("42"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Issue 42",
                Description = string.Empty,
                Labels = [AgentLabels.Error]
            });
        var repoProviderMock = new Mock<IRepositoryProvider>();
        repoProviderMock.Setup(r => r.SupportsServerSideBranchUpdate).Returns(true);
        repoProviderMock.Setup(r => r.ListAgentBranchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([branch]);

        var logger = Mock.Of<Serilog.ILogger>();
        var cacheManager = new ProviderCacheManager(Mock.Of<IProviderFactory>(), logger);
        cacheManager.RepoProviders[RepoProviderId] = repoProviderMock.Object;
        cacheManager.IssueProviders["ip-1"] = issueProviderMock.Object;
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, agentDonePrTruncated, _) = await new TemplatePoller(cacheManager, logger)
            .PollTemplateQueuesAsync([template], 3, statuses, reportIdx, reportStatus, notifyChange, CancellationToken.None);
        await new StaleBranchCleaner(logger).RunIfDueAsync(
            new StaleBranchCleanupRequest
            {
                RepoProvider = repoProviderMock.Object,
                IssueProvider = issueProviderMock.Object,
                AgentDonePrs = agentDonePrQueues[template.Id],
                WasInputTruncated = agentDonePrTruncated[template.Id],
                RepoProviderId = RepoProviderId,
                RepoTag = new KeyValuePair<string, object?>("repo_provider_id", RepoProviderId),
                Enabled = true,
                CleanupIntervalMinutes = 0
            },
            CancellationToken.None);

        repoProviderMock.Verify(r => r.DeleteBranchAsync(It.IsAny<BranchName>(), It.IsAny<CancellationToken>()), Times.Never,
            "the pull requests were never listed, so no branch is known to be stale");
    }

    // ── Human auto-merge PRs — poller filtering ───────────────────────────────

    [Fact]
    public async Task PollTemplateQueuesAsync_HumanPrWithAutoMerge_IsKept()
    {
        var humanPr = MakePr(20, "feature/human", hasAutoMerge: true);
        var (poller, _, _) = CreatePoller(preservesHistory: true, returnedPrs: [humanPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().ContainSingle()
            .Which.Number.Should().Be(20,
                "a non-draft human PR with auto-merge on a history-preserving provider should be kept");
    }

    [Fact]
    public async Task PollTemplateQueuesAsync_HumanPrWithoutAutoMerge_IsDropped()
    {
        var humanPr = MakePr(20, "feature/human", hasAutoMerge: false);
        var (poller, _, _) = CreatePoller(preservesHistory: true, returnedPrs: [humanPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().BeEmpty(
            "a human PR without auto-merge must be dropped regardless of preservesHistory");
    }

    [Fact]
    public async Task PollTemplateQueuesAsync_HumanDraftPrWithAutoMerge_IsDropped()
    {
        var humanPr = MakePr(20, "feature/human", hasAutoMerge: true, isDraft: true);
        var (poller, _, _) = CreatePoller(preservesHistory: true, returnedPrs: [humanPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().BeEmpty(
            "draft PRs are not ready to merge and must be dropped even when auto-merge is enabled");
    }

    [Fact]
    public async Task PollTemplateQueuesAsync_HumanPrWithAutoMerge_ProviderRewritesHistory_IsDropped()
    {
        var humanPr = MakePr(20, "feature/human", hasAutoMerge: true);
        var (poller, _, _) = CreatePoller(preservesHistory: false, returnedPrs: [humanPr]);
        var template = MakeTemplate(housekeepingEnabled: true);
        var (statuses, reportIdx, reportStatus, notifyChange) = MakeCallbacks();

        var (_, _, _, agentDonePrQueues, _, _) = await poller.PollTemplateQueuesAsync(
            [template], 3, statuses, reportIdx, reportStatus, notifyChange,
            CancellationToken.None);

        agentDonePrQueues["t-hk"].Should().BeEmpty(
            "providers that rebase (preservesHistory=false, e.g. GitLab) must not update human branches because rebase rewrites history");
    }
}
