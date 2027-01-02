using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Unit tests for <see cref="HubIssueOperations"/> covering uncovered branches:
/// - PostCommentViaIssueProviderAsync: null config, exception path
/// - PostIssueFeedbackCommentAsync: null feedback, null formatted comment, exception path
/// - AppendFeedbackLinkToPrBodyAsync: idempotency guard, null repo config, unparseable PR number,
///   remote body already contains section, exception in append
/// </summary>
public sealed class HubIssueOperationsTests
{
    private static PullRequestSummary OpenPullRequest(int number, string description) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = "T",
        Description = description,
        Labels = [],
        BranchName = "feature/x",
        TargetBranch = "main",
        Url = "https://example.com/pull",
        IsDraft = false
    };

    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<ILabelService> _labelService = new();
    private readonly Mock<ILogger> _logger = new();

    private HubIssueOperations CreateOps() =>
        new(_facade.Object, _labelService.Object, _logger.Object);

    private static PipelineRun MakeRun(
        string issueId = "org/repo#42",
        string issueCfgId = "issue-cfg-1",
        string repoCfgId = "repo-cfg-1",
        string? prNumber = null,
        string? prBody = null) => new()
        {
            RunId = "run-1",
            IssueIdentifier = issueId,
            IssueTitle = "Test",
            IssueProviderConfigId = issueCfgId,
            RepoProviderConfigId = repoCfgId,
            PullRequestNumber = prNumber,
            PullRequestBody = prBody
            // LabelTargetKind is computed from RunType — defaults to Issue
        };

    /// <summary>An implementation run whose issue tracker is "github", with an agent assigned.</summary>
    private static PipelineRun MakeImplementationRun(string runId = "run-1") =>
        PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = "GH-42",
            IssueTitle = "Test",
            IssueProviderConfigId = "github",
            RepoProviderConfigId = "github-repo",
            AgentId = "agent-1",
            AgentProviderConfigId = "kiro",
            InitiatedBy = "test",
            StartedAt = DateTimeOffset.UtcNow
        });

    private static ProviderConfig MakeConfig(string id = "github") =>
        new() { Id = id, Kind = ProviderKind.Issue, DisplayName = "GitHub", ProviderType = "GitHub" };

    // ── SwapLabelAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task SwapLabelAsync_DelegatesToLabelService()
    {
        var run = MakeRun();
        var ops = CreateOps();

        await ops.SwapLabelAsync(run, AgentLabels.Done);

        _labelService.Verify(s => s.SwapLabelAsync(
            run.ProviderConfigIdForLabel,
            run.IssueIdentifier,
            AgentLabels.Done,
            run.LabelTargetKind,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── PostCommentViaIssueProviderAsync — null config ─────────────────────

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_NullConfig_Throws()
    {
        var run = MakeRun();
        _facade.Setup(f => f.GetProviderConfigByIdAsync(run.IssueProviderConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var ops = CreateOps();

        await FluentActions.Awaiting(() => ops.PostCommentViaIssueProviderAsync(run, "body"))
            .Should().ThrowAsync<HubException>().WithMessage("*its connection was not found*");
    }

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_NullConfig_LogsWarning_NotError()
    {
        // Characterization: null issue config must log at Warning level (non-fatal path).
        var run = MakeRun();
        _facade.Setup(f => f.GetProviderConfigByIdAsync(run.IssueProviderConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var ops = CreateOps();
        await FluentActions.Awaiting(() => ops.PostCommentViaIssueProviderAsync(run, "body"))
            .Should().ThrowAsync<HubException>();

        // Warning must fire (delegated to ProviderConfigResolver.TryResolveAsync)
        _logger.Verify(l => l.Warning(
            It.IsAny<string>(),
            It.Is<string>(id => id == "issue-cfg-1"),
            It.Is<ProviderKind>(k => k == ProviderKind.Issue)), Times.AtLeastOnce);
        // Error must NOT fire for a non-fatal null-config miss
        // TODO [WARNING]: this Times.Never only covers ILogger.Error(string, params object[]).
        // Serilog also exposes ILogger.Error(string, object), ILogger.Error(string, object, object),
        // and ILogger.Error(string, object, object, object) overloads. If production code calls
        // _logger.Error(template, singleArg), Moq routes it to the single-arg overload and this
        // verify does not catch it. Add separate Times.Never verifies for the single- and
        // two-argument overloads to fully close the gap.
        _logger.Verify(l => l.Error(
            It.IsAny<string>(),
            It.IsAny<object[]>()), Times.Never);
    }

    // ── PostCommentViaIssueProviderAsync — provider throws ─────────────────

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_ProviderThrows_ThrowsWithoutTheProvidersText()
    {
        var run = MakeRun();
        var config = new ProviderConfig
        {
            Id = "issue-cfg-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Test"
        };
        _facade.Setup(f => f.GetProviderConfigByIdAsync(run.IssueProviderConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API rate limit"));
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var ops = CreateOps();

        await FluentActions.Awaiting(() => ops.PostCommentViaIssueProviderAsync(run, "body"))
            .Should().ThrowAsync<HubException>()
            .WithMessage("The comment on issue org/repo#42 was not posted");
    }

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_WhenValidationFails_Throws()
    {
        var config = MakeConfig();
        _facade.Setup(f => f.GetProviderConfigByIdAsync("github", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider down"));
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        await FluentActions.Awaiting(() => CreateOps().PostCommentViaIssueProviderAsync(MakeImplementationRun(), "body"))
            .Should().ThrowAsync<HubException>();
    }

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_CallerCancelled_PropagatesCancellation()
    {
        var run = MakeRun(issueCfgId: "github");
        var config = MakeConfig();
        _facade.Setup(f => f.GetProviderConfigByIdAsync("github", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var ops = CreateOps();

        await FluentActions.Awaiting(() => ops.PostCommentViaIssueProviderAsync(run, "body", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_OperatorTriage_ReturnsNullWithoutAProviderCall()
    {
        var run = MakeRun(issueCfgId: TriageConstants.ProviderConfigId);

        var ops = CreateOps();
        var result = await ops.PostCommentViaIssueProviderAsync(run, "body");

        result.Should().BeNull();
        _facade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    // ── PostCommentViaIssueProviderAsync — success ─────────────────────────

    [Fact]
    public async Task PostCommentViaIssueProviderAsync_Success_ReturnsCommentUrl()
    {
        var run = MakeRun();
        var config = new ProviderConfig
        {
            Id = "issue-cfg-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Test"
        };
        _facade.Setup(f => f.GetProviderConfigByIdAsync(run.IssueProviderConfigId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync("org/repo#42", "body", It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-1");
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var ops = CreateOps();
        var result = await ops.PostCommentViaIssueProviderAsync(run, "body");

        result.Should().Be("https://github.com/org/repo/issues/42#issuecomment-1");
    }

    // ── PostIssueFeedbackCommentAsync — null feedback ──────────────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NullFeedback_DoesNotPost()
    {
        // FeedbackCommentFormatter.FormatComment(null) returns null — early exit
        var run = MakeRun();
        run.Feedback = null;

        var ops = CreateOps();
        var delivered = await ops.PostIssueFeedbackCommentAsync(run);

        delivered.Should().BeTrue("there is nothing to deliver");
        _facade.Verify(f => f.GetProviderConfigByIdAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── PostIssueFeedbackCommentAsync — null IssueFeedback ─────────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NullIssueFeedback_DoesNotPost()
    {
        // run.Feedback.Issue is null → FeedbackCommentFormatter.FormatComment(null) returns null
        var run = MakeRun();
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = null
        };

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        _facade.Verify(f => f.GetProviderConfigByIdAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── PostIssueFeedbackCommentAsync — no PR number → no append ──────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NoPullRequestNumber_DoesNotAppendToPr()
    {
        var run = MakeRun(prNumber: null);
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "Some feedback" }
        };

        var config = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-1");
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(mockProvider.Object);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        // Comment was posted but no repo provider should be created (no PR number)
        _facade.Verify(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── PostIssueFeedbackCommentAsync — exception swallowed ────────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_Exception_IsSwallowed()
    {
        var run = MakeRun();
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback" }
        };

        // GetProviderConfigByIdAsync throws — outer catch must swallow
        _facade.Setup(f => f.GetProviderConfigByIdAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB failure"));

        var ops = CreateOps();
        var act = async () => await ops.PostIssueFeedbackCommentAsync(run);

        await act.Should().NotThrowAsync("PostIssueFeedbackCommentAsync must swallow all exceptions");
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_WhenExceptionThrown_IsSwallowed()
    {
        // Trigger via PostCommentViaIssueProviderAsync throwing internally
        // Use a run with no Feedback → FeedbackCommentFormatter returns null → returns early (safe path)
        // To hit the exception path, the config lookup must throw
        var run = MakeImplementationRun();
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback() // non-null issue feedback triggers comment posting
        };

        _facade.Setup(f => f.GetProviderConfigByIdAsync(
            It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db error"));

        var act = () => CreateOps().PostIssueFeedbackCommentAsync(run);
        await act.Should().NotThrowAsync(); // outer catch swallows it
    }

    // ── PostIssueFeedbackCommentAsync — delivery outcome ───────────────────
    // AgentJobLifecycleService marks the durable outbox row Completed only when the comment was
    // posted, so a failed or cancelled post must not look like a successful one.

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_ProviderThrows_ReturnsFalse_AndDoesNotLogPosted()
    {
        var run = MakeRun();
        run.Feedback = MakeIssueFeedback();
        SetupIssueProvider()
            .Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API rate limit"));

        var delivered = await CreateOps().PostIssueFeedbackCommentAsync(run);

        delivered.Should().BeFalse();
        VerifyPostedLog(Times.Never());
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_TimeoutWithoutCancellation_ReturnsFalse()
    {
        // An HTTP timeout surfaces as TaskCanceledException while the caller's token is still live:
        // that is a failed post, not a shutdown.
        var run = MakeRun();
        run.Feedback = MakeIssueFeedback();
        SetupIssueProvider()
            .Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("HttpClient.Timeout elapsed"));

        var delivered = await CreateOps().PostIssueFeedbackCommentAsync(run, CancellationToken.None);

        delivered.Should().BeFalse();
        VerifyPostedLog(Times.Never());
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NullIssueConfig_ReturnsFalse()
    {
        var run = MakeRun();
        run.Feedback = MakeIssueFeedback();
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var delivered = await CreateOps().PostIssueFeedbackCommentAsync(run);

        delivered.Should().BeFalse();
        VerifyPostedLog(Times.Never());
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_PostedWithoutUrl_ReturnsTrue_AndLogsPosted()
    {
        // GitLab returns no URL when it cannot build one; the comment is still posted.
        var run = MakeRun(prNumber: "88");
        run.Feedback = MakeIssueFeedback();
        SetupIssueProvider()
            .Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var delivered = await CreateOps().PostIssueFeedbackCommentAsync(run);

        delivered.Should().BeTrue();
        VerifyPostedLog(Times.Once());
        // No URL → nothing to link from the PR body
        _facade.Verify(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_CancelledDuringPost_PropagatesCancellation()
    {
        var run = MakeRun();
        run.Feedback = MakeIssueFeedback();
        using var stopping = new CancellationTokenSource();
        SetupIssueProvider()
            .Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<IssueIdentifier, string, CancellationToken>((_, _, ct) =>
            {
                stopping.Cancel();
                return Task.FromCanceled<string?>(ct);
            });

        var act = () => CreateOps().PostIssueFeedbackCommentAsync(run, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "the caller must see the cancellation so it leaves the outbox row for the relay");
        VerifyPostedLog(Times.Never());
    }

    private static RunFeedback MakeIssueFeedback() => new()
    {
        Outcome = FeedbackOutcome.Failure,
        CollectedAtUtc = DateTime.UtcNow,
        Harness = new HarnessFeedback(),
        Issue = new IssueFeedback { Description = "feedback" }
    };

    /// <summary>Resolves "issue-cfg-1" to a GitHub issue provider and returns the provider mock.</summary>
    private Mock<IIssueProvider> SetupIssueProvider()
    {
        var config = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        provider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(provider.Object);
        return provider;
    }

    private void VerifyPostedLog(Times times) =>
        _logger.Verify(l => l.Information(
            It.Is<string>(s => s.StartsWith("Posted issue feedback comment")),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<It.IsAnyType>()), times);

    // ── AppendFeedbackLinkToPrBodyAsync — idempotency guard (local body) ───

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_PrBodyAlreadyHasFeedbackSection_SkipsAppend()
    {
        var run = MakeRun(prNumber: "99", prBody: "Existing body\n\n## Agent Feedback\nAlready here.");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback text" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-2");
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockProvider.Object);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        // Repo provider should NOT be created — idempotency guard fired
        _facade.Verify(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── AppendFeedbackLinkToPrBodyAsync — null repo config ─────────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NullRepoConfig_DoesNotThrow()
    {
        var run = MakeRun(prNumber: "99", prBody: "Clean PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback text" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-3");
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockProvider.Object);

        // Repo config not found
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var ops = CreateOps();
        var act = async () => await ops.PostIssueFeedbackCommentAsync(run);

        await act.Should().NotThrowAsync("missing repo config should be handled gracefully");
        // Repo provider must not be created
        _facade.Verify(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_NullRepoConfig_LogsWarning_NotError()
    {
        // Characterization: null repo config in AppendFeedbackLinkToPrBodyAsync must log at Warning (non-fatal).
        var run = MakeRun(prNumber: "99", prBody: "Clean PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback text" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockIssueProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-log-test");
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        // Repo config not found → delegated to TryResolveAsync which logs Warning
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        // Warning must fire (from ProviderConfigResolver.TryResolveAsync)
        _logger.Verify(l => l.Warning(
            It.IsAny<string>(),
            It.Is<string>(id => id == "repo-cfg-1"),
            It.Is<ProviderKind>(k => k == ProviderKind.Repository)), Times.AtLeastOnce);
        // TODO [WARNING]: This test does not verify that GetProviderConfigByIdAsync was actually
        // invoked with "repo-cfg-1". The mock returns null by default for any unconfigured call,
        // so if production code used the wrong config ID (e.g. run.IssueProviderConfigId instead
        // of run.RepoProviderConfigId), the mock would still return null and the Warning assertion
        // would pass for the wrong reason. Add:
        //   _facade.Verify(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository,
        //       It.IsAny<CancellationToken>()), Times.Once);
        // to mirror the corresponding Verify in AgentHubIssueProxyTests.
    }

    // ── AppendFeedbackLinkToPrBodyAsync — unparseable PR number ────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_UnparseablePrNumber_DoesNotThrow()
    {
        var run = MakeRun(prNumber: "not-a-number", prBody: "Clean PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockProvider = new Mock<IIssueProvider>();
        mockProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-4");
        mockProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockProvider.Object);

        var repoConfig = new ProviderConfig { Id = "repo-cfg-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);

        var ops = CreateOps();
        var act = async () => await ops.PostIssueFeedbackCommentAsync(run);

        await act.Should().NotThrowAsync("unparseable PR number should be handled gracefully");
        // Repo provider must not be created (int.TryParse returns before CreateRepositoryProvider)
        _facade.Verify(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    // ── AppendFeedbackLinkToPrBodyAsync — remote body already has section ──

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_RemoteBodyAlreadyHasFeedbackSection_SkipsUpdate()
    {
        // local PullRequestBody is clean but provider returns body that already has the section
        var run = MakeRun(prNumber: "55", prBody: "clean local body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockIssueProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-5");
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        var repoConfig = new ProviderConfig { Id = "repo-cfg-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);

        var mockRepoProvider = new Mock<IRepositoryProvider>();
        // Remote body already has the section
        mockRepoProvider.Setup(r => r.GetOpenPullRequestAsync(55, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpenPullRequest(55, "remote body\n\n## Agent Feedback\nAlready appended."));
        mockRepoProvider.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepoProvider.Object);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        // UpdatePullRequestAsync must NOT be called (remote body already has feedback)
        mockRepoProvider.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── AppendFeedbackLinkToPrBodyAsync — append succeeds ──────────────────

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_HappyPath_AppendsFeedbackSectionToPr()
    {
        var run = MakeRun(prNumber: "77", prBody: "PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "The implementation skipped AC #3." }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockIssueProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-99");
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        var repoConfig = new ProviderConfig { Id = "repo-cfg-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(r => r.GetOpenPullRequestAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpenPullRequest(77, "PR body"));
        mockRepoProvider.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepoProvider.Object);

        var ops = CreateOps();
        await ops.PostIssueFeedbackCommentAsync(run);

        mockRepoProvider.Verify(r => r.UpdatePullRequestAsync(
            77,
            It.Is<string>(body => body.Contains("## Agent Feedback") && body.Contains("issuecomment-99")),
            (bool?)null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── AppendFeedbackLinkToPrBodyAsync — must not change draft state ─────
    // Regression: before the bool→bool? fix, this call passed markReady=false,
    // which triggered convertPullRequestToDraft on GitHub, silently converting
    // ready-for-review PRs back to draft after the pipeline completed successfully.

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_AppendFeedbackLink_DoesNotChangeDraftState()
    {
        // Arrange — simulate a run with a ready-for-review (non-draft) PR
        var run = MakeRun(prNumber: "55", prBody: "Existing PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Failure,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "Agent missed AC #2." }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockIssueProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/10#issuecomment-55");
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        var repoConfig = new ProviderConfig { Id = "repo-cfg-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(r => r.GetOpenPullRequestAsync(55, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OpenPullRequest(55, "Existing PR body"));
        mockRepoProvider.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockRepoProvider.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepoProvider.Object);

        var ops = CreateOps();

        // Act
        await ops.PostIssueFeedbackCommentAsync(run);

        // Assert — markReady must be null (body-only update), never false.
        // Passing false would trigger convertPullRequestToDraft on GitHub,
        // silently converting a ready-for-review PR back to draft.
        mockRepoProvider.Verify(r => r.UpdatePullRequestAsync(
            55,
            It.IsAny<string>(),
            (bool?)null,
            It.IsAny<CancellationToken>()), Times.Once,
            "Feedback append must pass markReady=null to avoid converting a ready PR back to draft");

        mockRepoProvider.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(),
            It.IsAny<string>(),
            false,
            It.IsAny<CancellationToken>()), Times.Never,
            "Feedback append must never pass markReady=false — that would call convertPullRequestToDraft");
    }

    // ── AppendFeedbackLinkToPrBodyAsync — exception in append is swallowed ─

    [Fact]
    public async Task PostIssueFeedbackCommentAsync_AppendThrows_IsSwallowed()
    {
        var run = MakeRun(prNumber: "88", prBody: "PR body");
        run.Feedback = new RunFeedback
        {
            Outcome = FeedbackOutcome.Success,
            CollectedAtUtc = DateTime.UtcNow,
            Harness = new HarnessFeedback(),
            Issue = new IssueFeedback { Description = "feedback" }
        };

        var issueConfig = new ProviderConfig { Id = "issue-cfg-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("issue-cfg-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockIssueProvider.Setup(p => p.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/issues/42#issuecomment-88");
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        var repoConfig = new ProviderConfig { Id = "repo-cfg-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Test" };
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-cfg-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfig);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(r => r.GetOpenPullRequestAsync(88, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub API unavailable"));
        mockRepoProvider.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _facade.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(mockRepoProvider.Object);

        var ops = CreateOps();
        var delivered = await ops.PostIssueFeedbackCommentAsync(run);

        delivered.Should().BeTrue("the comment was posted, so a failed PR-body append must not make the relay post it again");
    }
}
