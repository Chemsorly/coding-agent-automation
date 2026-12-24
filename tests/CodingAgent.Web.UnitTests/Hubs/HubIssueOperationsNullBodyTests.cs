using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Tests for <see cref="HubIssueOperations"/>: the feedback link is added to the description the pull request has now, and
/// the description stays untouched when it cannot be read or the pull request is not open.
/// Also verifies that <c>run.PullRequestBody</c> is mutated after a successful append.
/// </summary>
public sealed class HubIssueOperationsNullBodyTests
{
    private static PullRequestSummary OpenPullRequest(int number, string description) => new()
    {
        Number = number, Identifier = number.ToString(), Title = "T", Description = description, Labels = [],
        BranchName = "feature/x", TargetBranch = "main", Url = "https://example.com/pull", IsDraft = false
    };

    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<ILabelService> _labelService = new();
    private readonly Mock<ILogger> _logger = new();

    private HubIssueOperations CreateOps() =>
        new(_facade.Object, _labelService.Object, _logger.Object);

    private static RunFeedback WithIssueFeedback(string description = "Some feedback") =>
        new()
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = description }
        };

    private void SetupIssueProvider(string issueConfigId = "ic-1",
        string commentUrl = "https://github.com/org/repo/issues/1#issuecomment-1")
    {
        var issueConfig = new ProviderConfig { Id = issueConfigId, Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync(issueConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(commentUrl);
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockProvider.Object);
    }

    // ── The description cannot be read ──

    [Fact]
    public async Task AppendFeedback_PullRequestIsNotOpen_LeavesTheDescriptionAlone()
    {
        // Arrange: run has a local PullRequestBody; remote returns null
        var run = new PipelineRun
        {
            RunId = "run-1",
            IssueIdentifier = "org/repo#1",
            IssueTitle = "T",
            IssueProviderConfigId = "ic-1",
            RepoProviderConfigId = "rc-1",
            PullRequestNumber = "42",
            PullRequestBody = "Local PR body without feedback section"
        };
        run.Feedback = WithIssueFeedback();

        SetupIssueProvider();

        var repoConfig = new ProviderConfig { Id = "rc-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("rc-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PullRequestSummary?)null);
        mockRepo.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepo.Object);

        var ops = CreateOps();

        // Act
        await ops.PostIssueFeedbackCommentAsync(run);

        mockRepo.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AppendFeedback_ReadingThePullRequestFails_LeavesTheDescriptionAlone()
    {
        // The read fails: nothing may be written, and the failure must not reach the caller
        var run = new PipelineRun
        {
            RunId = "run-2",
            IssueIdentifier = "org/repo#2",
            IssueTitle = "T",
            IssueProviderConfigId = "ic-1",
            RepoProviderConfigId = "rc-1",
            PullRequestNumber = "99",
            PullRequestBody = null
        };
        run.Feedback = WithIssueFeedback();

        SetupIssueProvider();

        var repoConfig = new ProviderConfig { Id = "rc-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("rc-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.GetOpenPullRequestAsync(99, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("api down"));
        mockRepo.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepo.Object);

        var ops = CreateOps();

        var act = async () => await ops.PostIssueFeedbackCommentAsync(run);
        await act.Should().NotThrowAsync();

        mockRepo.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── run.PullRequestBody is mutated after successful append ────────────

    [Fact]
    public async Task AppendFeedback_SuccessfulAppend_MutatesRunPullRequestBody()
    {
        var run = new PipelineRun
        {
            RunId = "run-3",
            IssueIdentifier = "org/repo#3",
            IssueTitle = "T",
            IssueProviderConfigId = "ic-1",
            RepoProviderConfigId = "rc-1",
            PullRequestNumber = "77",
            PullRequestBody = "Original body"
        };
        run.Feedback = WithIssueFeedback("Great job on AC #1.");

        SetupIssueProvider(commentUrl: "https://github.com/org/repo/issues/3#issuecomment-77");

        var repoConfig = new ProviderConfig { Id = "rc-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("rc-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpenPullRequest(77, "Original body"));  // remote matches local
        mockRepo.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepo.Object);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        // run.PullRequestBody must be updated to include the feedback section
        run.PullRequestBody.Should().Contain("## Agent Feedback",
            "AppendFeedbackLinkToPrBodyAsync must mutate run.PullRequestBody after successful UpdatePullRequestAsync");
        run.PullRequestBody.Should().Contain("issuecomment-77",
            "The appended body must reference the comment URL");
    }
}
