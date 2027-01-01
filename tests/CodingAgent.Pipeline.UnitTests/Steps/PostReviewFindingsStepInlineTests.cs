using AwesomeAssertions;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.UnitTests.Services;
using Moq;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="PostReviewFindingsStep"/> inline comment orchestration.
/// Tests inline comment posting, body-only fallback, retry loop, dismiss/collapse,
/// degradation tracking, and failure handling.
/// Feature: 026-inline-review-comments, Requirements: Req 6, 10, 11, 12, 15. Properties: P8.
/// </summary>
public class PostReviewFindingsStepInlineTests : IDisposable
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IRepositoryProvider> _repoProvider = new();
    private readonly Mock<IAgentPhaseExecutor> _agentExecution = new();
    private readonly CaptureSink _sink = new();
    private readonly Serilog.ILogger _logger;
    private readonly List<CancellationTokenSource> _tokenSources = new();
    private readonly List<string> _workspaces = new();

    private const string NoLocationFindings = "[CRITICAL] — General security concern without file reference";
    private const string LocatedFindings = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";
    private const string TruncationNotice = "\n\n...[output truncated for brevity]...";

    private readonly ReviewerConfiguration _securityReviewer = Reviewer("SecurityBot");

    public PostReviewFindingsStepInlineTests() =>
        _logger = new Serilog.LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger();

    private PipelineStepContext BuildContext(
        PipelineRun run,
        bool supportsInline = false,
        bool inlineEnabled = false,
        FindingSeverity severityThreshold = FindingSeverity.Warning,
        int maxInlineComments = 15,
        int maxRetries = 1,
        IReadOnlyList<ReviewerConfiguration>? resolvedReviewerConfigs = null)
    {
        _repoProvider.Setup(r => r.SupportsInlineReviewComments).Returns(supportsInline);

        var cts = new CancellationTokenSource();
        _tokenSources.Add(cts);

        var config = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = "/tmp",
            CodeReview = new CodeReviewConfiguration
            {
                InlineComments = new InlineCommentSettings
                {
                    Enabled = inlineEnabled,
                    SeverityThreshold = severityThreshold,
                    MaxInlineComments = maxInlineComments,
                    MaxRetries = maxRetries,
                    OrderBySeverity = true
                }
            }
        };

        var context = new PipelineStepContext
        {
            Run = run,
            Config = config,
            RepoProvider = _repoProvider.Object,
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = cts,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = _agentExecution.Object,
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = _logger,
            ResolvedReviewerConfigs = resolvedReviewerConfigs
        };

        return context;
    }

    private static PipelineRun BuildRun(string prNumber = "42", string? workspacePath = "/workspace")
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = prNumber,
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            WorkspacePath = workspacePath,
            CodeReviewAgentsRun = new[] { "SecurityBot" }
        };
        return run;
    }

    // ─── Helpers for the follow-up tests ──────────────────────────────────────

    private static ReviewerConfiguration Reviewer(string agentName) => new()
    {
        DisplayName = $"{agentName} Review",
        Agents = new[] { new ReviewAgent { Name = agentName, Prompt = "Review the change" } }
    };

    private static PipelineRun BuildRunWithFindings(
        string securityBotOutput = NoLocationFindings, string workspacePath = "/workspace")
    {
        var run = BuildRun(workspacePath: workspacePath);
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = securityBotOutput;
        return run;
    }

    /// <summary>
    /// A context in which a follow-up can be sent: inline comments are on, and the reviewer configuration, the issue
    /// and the parsed issue are present. A test that expects no follow-up takes away only the part it is about.
    /// </summary>
    private PipelineStepContext BuildFollowUpContext(
        PipelineRun run, int maxRetries, bool withIssue = true, bool withParsedIssue = true)
    {
        var context = BuildContext(run, supportsInline: true, inlineEnabled: true, maxRetries: maxRetries,
            resolvedReviewerConfigs: new[] { _securityReviewer });

        if (withIssue)
        {
            context.Issue = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Test PR",
                Description = "Test body",
                Labels = Array.Empty<string>()
            };
        }

        if (withParsedIssue)
        {
            context.ParsedIssue = new ParsedIssue
            {
                RequirementsSection = "Test requirements",
                AcceptanceCriteria = Array.Empty<string>()
            };
        }

        return context;
    }

    /// <summary>
    /// Answers the follow-ups in order, repeating the last answer, and returns the prompts received.
    /// </summary>
    private List<string> SetupFollowUps(params Func<string>[] answers)
    {
        var prompts = new List<string>();
        _agentExecution.Setup(a => a.ExecuteFollowUpAsync(
                It.IsAny<AgentPhaseContext>(), It.IsAny<ReviewerConfiguration>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<AgentPhaseContext, ReviewerConfiguration, string, CancellationToken>((_, _, prompt, _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult(answers[Math.Min(prompts.Count, answers.Length) - 1]());
            });
        return prompts;
    }

    private void VerifyFollowUpCount(Times times) =>
        _agentExecution.Verify(a => a.ExecuteFollowUpAsync(
            It.IsAny<AgentPhaseContext>(), It.IsAny<ReviewerConfiguration>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    /// <summary>Records every submission with comments; <paramref name="rejectedWith"/> makes the provider refuse it.</summary>
    private List<ReviewSubmission> CaptureSubmissions(string? rejectedWith = null)
    {
        var submissions = new List<ReviewSubmission>();
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
                42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .Callback<int, ReviewSubmission, CancellationToken>((_, submission, _) => submissions.Add(submission))
            .Returns(() => rejectedWith is null
                ? Task.CompletedTask
                : Task.FromException(new HttpRequestException(rejectedWith)));
        return submissions;
    }

    /// <summary>
    /// Records every body-only review. On the bot's own pull request GitHub refuses a request for changes.
    /// </summary>
    private List<(string Body, PullRequestReviewType Type)> CaptureBodyOnlyReviews(bool ownPullRequest = false)
    {
        var reviews = new List<(string Body, PullRequestReviewType Type)>();
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
                42, It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .Returns<int, string, PullRequestReviewType, CancellationToken>((_, body, type, _) =>
            {
                reviews.Add((body, type));
                return ownPullRequest && type == PullRequestReviewType.RequestChanges
                    ? Task.FromException(new HttpRequestException(OwnPrRefusal))
                    : Task.CompletedTask;
            });
        return reviews;
    }

    /// <summary>One review was submitted, with the comment that <see cref="LocatedFindings"/> turns into.</summary>
    private static void AssertSingleLocatedComment(List<ReviewSubmission> submissions)
    {
        submissions.Should().HaveCount(1);
        submissions[0].Comments.Should().Equal(new ReviewComment
        {
            Path = "src/Service.cs",
            Line = 42,
            Side = DiffSide.Right,
            Body = "🔴 **CRITICAL**: SQL injection vulnerability\n— *SecurityBot*"
        });
    }

    private static void AssertSingleSubmissionWithoutComments(List<ReviewSubmission> submissions)
    {
        submissions.Should().HaveCount(1);
        submissions[0].Comments.Should().BeEmpty();
    }

    private LogEvent AssertSingleLog(LogEventLevel level, string templateText) =>
        _sink.Events.Should().ContainSingle(e =>
            e.Level == level && e.MessageTemplate.Text.Contains(templateText, StringComparison.Ordinal)).Subject;

    // ─── (a) Inline comments posted when enabled + supported ───────────────────

    [Fact]
    public async Task ExecuteAsync_InlineEnabled_ProviderSupportsInline_SubmitsReviewSubmissionWithComments()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Verify the ReviewSubmission overload was called with non-empty Comments
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42,
            It.Is<ReviewSubmission>(s => s.Comments.Count > 0 && s.CommitId == "abc123"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── (b) Body-only when disabled ──────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_InlineDisabled_SubmitsBodyOnly()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var context = BuildContext(run, supportsInline: false, inlineEnabled: false);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Verify body-only overload was called with RequestChanges (criticals present)
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── (c) Body-only when provider doesn't support inline ───────────────────

    [Fact]
    public async Task ExecuteAsync_InlineEnabled_ProviderDoesNotSupportInline_SubmitsBodyOnly()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var context = BuildContext(run, supportsInline: false, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Verify body-only overload was called with RequestChanges (criticals present)
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── (d) Retry loop invokes ExecuteFollowUpAsync per-agent ────────────────

    [Fact]
    public async Task ExecuteAsync_AgentHasMarkersButNoLocation_InvokesExecuteFollowUpAsync()
    {
        // Three retries are allowed and the first answer is good, so one call shows that asking stops after a success.
        var run = BuildRunWithFindings();
        var prompts = SetupFollowUps(() => LocatedFindings);
        var submissions = CaptureSubmissions();
        var context = BuildFollowUpContext(run, maxRetries: 3);
        using var cts = new CancellationTokenSource();

        await new PostReviewFindingsStep().ExecuteAsync(context, cts.Token);

        VerifyFollowUpCount(Times.Once());
        _agentExecution.Verify(a => a.ExecuteFollowUpAsync(
            It.Is<AgentPhaseContext>(c => c.Run == run), _securityReviewer, It.IsAny<string>(), cts.Token), Times.Once);
        prompts[0].Should().EndWith(NoLocationFindings);
        AssertSingleLocatedComment(submissions);
    }

    // ─── (e) 422 triggers body-only retry ─────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_SubmissionThrows_RetriesBodyOnly()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // First call (ReviewSubmission overload) throws, second call (body-only) succeeds
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("422 Validation Failed"));
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        // Verify body-only fallback was called with RequestChanges after the ReviewSubmission failure
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── (f) Degradation tracked on PipelineRun ───────────────────────────────

    [Fact]
    public async Task ExecuteAsync_SubmissionFails_SetsDegradationOnPipelineRun()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // ReviewSubmission overload throws
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("422 Validation Failed"));
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        run.InlineCommentsDegraded.Should().BeTrue();
        run.InlineCommentsDegradedReason.Should().NotBeNullOrEmpty();
        run.InlineCommentsDegradedReason.Should().Contain("422 Validation Failed");
    }

    // ─── (g) Dismiss called before submit ─────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_SupportsInline_DismissCalledBeforeSubmit()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        var callOrder = new List<string>();

        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("dismiss"))
            .Returns(Task.CompletedTask);
        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("submit"))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        callOrder.Should().ContainInOrder("dismiss", "submit");
        _repoProvider.Verify(r => r.DismissPreviousReviewAsync(
            42, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── (h) Collapse fallback for non-inline providers ───────────────────────

    [Fact]
    public async Task ExecuteAsync_ProviderDoesNotSupportInline_CollapsesExistingReviews()
    {
        var run = BuildRun();
        run.CodeReviewAgentsRun = new[] { "StyleBot" };
        run.SetCodeReviewCounts(0, 1, 0);
        run.CodeReviewAgentFindings["StyleBot"] = "[WARNING] Naming issues";

        // Simulate existing review comment found on first call, then null (collapsed)
        var callCount = 0;
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(
            42, CommentMarkers.PrReview, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref callCount) == 1 ? 99999L : null);
        _repoProvider.Setup(r => r.UpdateReviewCommentAsync(
            42, 99999L, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: false, inlineEnabled: false);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Verify collapse was called (FindExistingReviewCommentAsync + UpdateReviewCommentAsync)
        _repoProvider.Verify(r => r.FindExistingReviewCommentAsync(
            42, CommentMarkers.PrReview, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        _repoProvider.Verify(r => r.UpdateReviewCommentAsync(
            42, 99999L, It.Is<string>(body => body.Contains("Superseded")), It.IsAny<CancellationToken>()), Times.Once);
        // Verify DismissPreviousReviewAsync was NOT called (non-inline provider)
        _repoProvider.Verify(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── (i) Failure handling ──────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_AllSubmissionsFail_FailsRunAndStops()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Both ReviewSubmission and body-only overloads throw
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("422 Validation Failed"));
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("500 Internal Server Error"));

        _callbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>())).Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        // The step does not throw; it fails the run
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        run.FinalLabel.Should().Be(AgentLabels.Error);
        _repoProvider.Verify(r => r.DismissPreviousReviewAsync(
            42, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InlineFailsButBodyOnlySucceeds_Continues()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("422 Validation Failed"));
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        run.FailureReason.Should().BeNull();
        run.InlineCommentsDegraded.Should().BeTrue();
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── (j) "Findings by Location" section appended for non-inline providers ─

    [Fact]
    public async Task ExecuteAsync_NonInlineProvider_InlineEnabled_BodyOnlyWithFindingsByLocation()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 1, 0);
        run.CodeReviewAgentFindings["SecurityBot"] =
            "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability\n[WARNING] src/Controller.cs:10 — Missing validation";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        string? postedBody = null;
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, body, _, _) => postedBody = body)
            .Returns(Task.CompletedTask);

        // Provider doesn't support inline, but inline is enabled — should append "Findings by Location"
        var context = BuildContext(run, supportsInline: false, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // The body should be posted with RequestChanges (criticals/warnings present)
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);

        // Verify body-only was called (not ReviewSubmission overload)
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Additional: InlineCommentsPosted tracked on success ──────────────────

    [Fact]
    public async Task ExecuteAsync_SuccessfulInlineSubmission_TracksInlineCommentsPosted()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(2, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] =
            "[CRITICAL] src/Service.cs:42 — SQL injection\n[CRITICAL] src/Auth.cs:10 — Missing auth check";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("abc123");
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        run.InlineCommentsPosted.Should().BeGreaterThan(0);
        run.InlineCommentsDegraded.Should().BeFalse();
    }

    // ─── (k) GetHeadCommitShaAsync failure still submits with null CommitId ───

    [Fact]
    public async Task ExecuteAsync_GetHeadCommitShaFails_SubmitsWithNullCommitId()
    {
        var run = BuildRun();
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        _repoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Git HEAD not found"));
        _repoProvider.Setup(r => r.DismissPreviousReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var context = BuildContext(run, supportsInline: true, inlineEnabled: true);
        var step = new PostReviewFindingsStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        // Verify submission still happens with CommitId = null
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42,
            It.Is<ReviewSubmission>(s => s.CommitId == null && s.Comments.Count > 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── (l) No reviewer configuration for the agent skips retry ──────────────

    [Fact]
    public Task ExecuteAsync_ResolvedReviewerConfigsNull_SkipsRetry_SubmitsBodyOnly() =>
        AssertNoFollowUpWithReviewerConfigsAsync(null);

    [Fact]
    public Task ExecuteAsync_NoResolvedReviewerConfigHasTheAgent_SkipsRetry_SubmitsBodyOnly() =>
        AssertNoFollowUpWithReviewerConfigsAsync(new[] { Reviewer("StyleBot") });

    private async Task AssertNoFollowUpWithReviewerConfigsAsync(IReadOnlyList<ReviewerConfiguration>? reviewerConfigs)
    {
        var run = BuildRunWithFindings();
        var submissions = CaptureSubmissions();
        var context = BuildFollowUpContext(run, maxRetries: 1);
        context.ResolvedReviewerConfigs = reviewerConfigs;

        await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        VerifyFollowUpCount(Times.Never());
        AssertSingleSubmissionWithoutComments(submissions);
        run.InlineCommentsDegraded.Should().BeFalse();
    }

    // ─── (m) Unavailable pipeline context skips retry and degrades ────────────

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ExecuteAsync_IssueOrParsedIssueMissing_SkipsRetryAndMarksInlineCommentsDegraded(
        bool withIssue, bool withParsedIssue)
    {
        var run = BuildRunWithFindings();
        var submissions = CaptureSubmissions();
        var context = BuildFollowUpContext(run, maxRetries: 1, withIssue, withParsedIssue);

        await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        VerifyFollowUpCount(Times.Never());
        AssertSingleSubmissionWithoutComments(submissions);
        run.InlineCommentsDegraded.Should().BeTrue();
        run.InlineCommentsDegradedReason.Should().Be("Retry skipped: pipeline context unavailable for follow-up prompts.");
    }

    // ─── (n) Follow-up attempts ───────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_SecondFollowUpHasLocation_SubmitsItsCommentAfterTwoCalls()
    {
        const string firstAnswer = "[CRITICAL] — The first answer still names no file";
        var run = BuildRunWithFindings();
        var prompts = SetupFollowUps(() => firstAnswer, () => LocatedFindings);
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 2), CancellationToken.None);

        VerifyFollowUpCount(Times.Exactly(2));
        prompts[0].Should().EndWith(NoLocationFindings);
        prompts[1].Should().EndWith(firstAnswer).And.NotContain(NoLocationFindings);
        AssertSingleLocatedComment(submissions);
        run.InlineCommentsDegraded.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_NoFollowUpHasLocation_AsksTheAllowedNumberOfTimesAndSubmitsNoComments()
    {
        var run = BuildRunWithFindings();
        SetupFollowUps(() => NoLocationFindings);
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 3), CancellationToken.None);

        VerifyFollowUpCount(Times.Exactly(3));
        AssertSingleSubmissionWithoutComments(submissions);
        run.InlineCommentsDegraded.Should().BeFalse();
        AssertSingleLog(LogEventLevel.Warning, "retries exhausted");
    }

    [Theory]
    [InlineData(false)] // the follow-up answers with nothing
    [InlineData(true)]  // the follow-up throws
    public async Task ExecuteAsync_FollowUpGivesNoAnswer_AsksAgainWithTheSameOutput(bool throws)
    {
        Func<string> failedFollowUp = throws
            ? () => throw new HttpRequestException("503 Service Unavailable")
            : () => string.Empty;
        var run = BuildRunWithFindings();
        var prompts = SetupFollowUps(failedFollowUp, () => LocatedFindings);
        var submissions = CaptureSubmissions();

        var result = await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 2), CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        VerifyFollowUpCount(Times.Exactly(2));
        prompts[1].Should().EndWith(NoLocationFindings);
        AssertSingleLocatedComment(submissions);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledDuringFollowUp_LeavesTheStepWithoutSubmittingAReview()
    {
        var run = BuildRunWithFindings();
        using var cts = new CancellationTokenSource();
        SetupFollowUps(() =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var context = BuildFollowUpContext(run, maxRetries: 2);

        var act = () => new PostReviewFindingsStep().ExecuteAsync(context, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyFollowUpCount(Times.Once());
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            It.IsAny<int>(), It.IsAny<ReviewSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()),
            Times.Never);
        run.FailureReason.Should().BeNull();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ExecuteAsync_ConfiguredRetries_AsksAtMostFiveTimes(int configuredRetries)
    {
        var run = BuildRunWithFindings();
        SetupFollowUps(() => NoLocationFindings);
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, configuredRetries), CancellationToken.None);

        VerifyFollowUpCount(Times.Exactly(5));
        AssertSingleSubmissionWithoutComments(submissions);
    }

    [Fact]
    public async Task ExecuteAsync_RetriesDisabled_SendsNoFollowUpAndStillSubmits()
    {
        var run = BuildRunWithFindings();
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 0), CancellationToken.None);

        VerifyFollowUpCount(Times.Never());
        AssertSingleSubmissionWithoutComments(submissions);
        AssertSingleLog(LogEventLevel.Information, "retries disabled (MaxRetries=0)");
    }

    [Fact]
    public async Task ExecuteAsync_RetriesDisabledAndNoContext_DoesNotMarkInlineCommentsDegraded()
    {
        // With no retries allowed the step must not even try to build the follow-up context.
        var run = BuildRunWithFindings();
        var context = BuildFollowUpContext(run, maxRetries: 0, withIssue: false, withParsedIssue: false);

        await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        run.InlineCommentsDegraded.Should().BeFalse();
    }

    [Theory]
    [InlineData("[CRITICAL] — No file named", 1)]
    [InlineData("[WARNING] — No file named", 1)]
    [InlineData("[SUGGESTION] — No file named", 1)]
    [InlineData("The change looks good.", 0)]
    public async Task ExecuteAsync_OutputWithoutLocation_IsFollowedUpOnlyWhenItNamesASeverity(
        string output, int expectedCalls)
    {
        var run = BuildRunWithFindings(output);
        SetupFollowUps(() => LocatedFindings);
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 1), CancellationToken.None);

        VerifyFollowUpCount(Times.Exactly(expectedCalls));
        submissions.Should().HaveCount(1);
        submissions[0].Comments.Should().HaveCount(expectedCalls);
    }

    [Fact]
    public async Task ExecuteAsync_ReviewerConfigNamesTheAgentInAnotherCase_SendsTheFollowUp()
    {
        var run = BuildRunWithFindings();
        SetupFollowUps(() => LocatedFindings);
        var context = BuildFollowUpContext(run, maxRetries: 1);
        context.ResolvedReviewerConfigs = new[] { Reviewer("securitybot") };

        await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        VerifyFollowUpCount(Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_OneAgentWithEmptyFindings_SendsTheFollowUpOnlyToTheOtherAgent()
    {
        var run = BuildRunWithFindings();
        run.CodeReviewAgentsRun = new[] { "StyleBot", "SecurityBot" };
        run.CodeReviewAgentFindings["StyleBot"] = string.Empty;
        SetupFollowUps(() => LocatedFindings);
        var submissions = CaptureSubmissions();
        var context = BuildFollowUpContext(run, maxRetries: 1);
        context.ResolvedReviewerConfigs = new[] { Reviewer("StyleBot"), _securityReviewer };

        await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        VerifyFollowUpCount(Times.Once());
        _agentExecution.Verify(a => a.ExecuteFollowUpAsync(
            It.IsAny<AgentPhaseContext>(), _securityReviewer, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        AssertSingleLocatedComment(submissions);
        var warning = AssertSingleLog(LogEventLevel.Warning, "produced empty findings output");
        ((ScalarValue)warning.Properties["AgentName"]).Value.Should().Be("StyleBot");
    }

    // ─── (o) Length of the previous answer in the follow-up prompt ────────────

    [Theory]
    [InlineData(8000, false)]
    [InlineData(8001, true)]
    public async Task ExecuteAsync_LongAgentOutput_IsCutInTheFirstPromptAboveTheLimit(int length, bool cut)
    {
        var output = FindingsOfLength(length);
        var run = BuildRunWithFindings(output);
        var prompts = SetupFollowUps(() => LocatedFindings);

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 1), CancellationToken.None);

        VerifyFollowUpCount(Times.Once());
        AssertPromptCarries(prompts[0], output, cut);
    }

    [Theory]
    [InlineData(8000, false)]
    [InlineData(8001, true)]
    public async Task ExecuteAsync_LongFollowUpAnswer_IsCutInTheNextPromptAboveTheLimit(int length, bool cut)
    {
        var answer = FindingsOfLength(length);
        var run = BuildRunWithFindings();
        var prompts = SetupFollowUps(() => answer, () => LocatedFindings);

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 2), CancellationToken.None);

        VerifyFollowUpCount(Times.Exactly(2));
        AssertPromptCarries(prompts[1], answer, cut);
    }

    /// <summary>
    /// A finding without a location of exactly <paramref name="length"/> characters, whose last character occurs
    /// nowhere else.
    /// </summary>
    private static string FindingsOfLength(int length)
    {
        const string start = "[CRITICAL] — ";
        // Short words: a single long token makes the parser's file:line patterns backtrack for seconds.
        var words = string.Concat(Enumerable.Repeat("word ", length / 5));
        return start + words[..(length - start.Length - 1)] + "§";
    }

    private static void AssertPromptCarries(string prompt, string previousAnswer, bool cut)
    {
        prompt.Should().EndWith(cut ? previousAnswer[..8000] + TruncationNotice : previousAnswer);
        prompt.Contains(TruncationNotice, StringComparison.Ordinal).Should().Be(cut);
        prompt.Contains('§').Should().Be(!cut);
    }

    // ─── (p) What the posted review says about its inline comments ────────────

    private const string FailedNotice =
        "⚠️ The inline comments could not be posted. All findings are in this review body.";

    private const string SkippedNotice =
        "⚠️ The follow-up for missing file and line references was skipped, so some findings have no inline comment.";

    private const string OwnPrRefusal = "Can not request changes on your own pull request";
    private const string OutsideDiffFindings = "[CRITICAL] src/Other.cs:7 — Outside the diff";

    private static string PostedNotice(int count) => $"📍 **{count} inline comment(s) posted.**";

    /// <summary>Checks all three notices, so that a notice which does not belong there fails the test too.</summary>
    private static void AssertNotices(string body, int? posted = null, bool failed = false, bool skipped = false)
    {
        if (posted is { } count)
            body.Should().Contain(PostedNotice(count));
        else
            body.Should().NotContain("inline comment(s) posted");

        if (failed)
            body.Should().Contain(FailedNotice);
        else
            body.Should().NotContain("could not be posted");

        if (skipped)
            body.Should().Contain(SkippedNotice);
        else
            body.Should().NotContain("was skipped");
    }

    /// <summary>Checks that a body still is the review: the marker that later runs search for, and the finding.</summary>
    private static void AssertHoldsReview(string body, string finding)
    {
        body.Should().StartWith(CommentMarkers.PrReview);
        body.Should().Contain(finding);
    }

    /// <summary>A temporary workspace whose diff adds exactly the given lines.</summary>
    private string WorkspaceWithDiff(params (string Path, int Line)[] addedLines)
    {
        var workspace = Directory.CreateTempSubdirectory("review-notice-").FullName;
        _workspaces.Add(workspace);
        var diffPath = Path.Combine(workspace, AgentWorkspacePaths.FullDiffFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(diffPath)!);
        File.WriteAllText(diffPath, string.Concat(addedLines.Select(added =>
            $"diff --git a/{added.Path} b/{added.Path}\n--- a/{added.Path}\n+++ b/{added.Path}\n" +
            $"@@ -{added.Line},0 +{added.Line} @@\n+added line\n")));
        return workspace;
    }

    /// <summary>SecurityBot names a line. StyleBot does not, and without the issue its follow-up is skipped.</summary>
    private PipelineStepContext BuildContextWithOneCommentAndOneSkippedFollowUp()
    {
        var run = BuildRunWithFindings(LocatedFindings);
        run.CodeReviewAgentsRun = new[] { "SecurityBot", "StyleBot" };
        run.CodeReviewAgentFindings["StyleBot"] = "[WARNING] — Naming is inconsistent";
        return BuildFollowUpContext(run, maxRetries: 1, withIssue: false);
    }

    [Fact]
    public async Task ExecuteAsync_InlineSubmissionRejected_RetryBodyNamesTheFailureAndNoCount()
    {
        var run = BuildRunWithFindings(LocatedFindings);
        var submissions = CaptureSubmissions(rejectedWith: "422 Validation Failed");
        var bodyOnly = CaptureBodyOnlyReviews();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true), CancellationToken.None);

        AssertNotices(submissions.Should().ContainSingle().Subject.Body, posted: 1);
        var retryBody = bodyOnly.Should().ContainSingle().Subject.Body;
        AssertNotices(retryBody, failed: true);
        AssertHoldsReview(retryBody, LocatedFindings);
        retryBody.Should().NotContain("422 Validation Failed");
    }

    [Fact]
    public async Task ExecuteAsync_InlineSubmissionAccepted_BodyCountsTheSubmittedComments()
    {
        // Four findings make three comments (two share a line), and the diff holds the lines of two of them.
        var workspace = WorkspaceWithDiff(("src/Service.cs", 42), ("src/Auth.cs", 10));
        var run = BuildRunWithFindings(
            "[CRITICAL] src/Service.cs:42 — SQL injection\n" +
            "[WARNING] src/Service.cs:42 — Input is not validated\n" +
            "[CRITICAL] src/Auth.cs:10 — Missing auth check\n" +
            OutsideDiffFindings, workspace);
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true), CancellationToken.None);

        var submission = submissions.Should().ContainSingle().Subject;
        submission.Comments.Should().HaveCount(2);
        AssertNotices(submission.Body, posted: 2);
        AssertHoldsReview(submission.Body, OutsideDiffFindings);
    }

    [Theory]
    [InlineData(NoLocationFindings)]  // no finding names a line
    [InlineData(OutsideDiffFindings)] // the diff filter removes the only comment
    public async Task ExecuteAsync_NoCommentToSubmit_BodyCarriesNoNotice(string findings)
    {
        var run = BuildRunWithFindings(findings, WorkspaceWithDiff(("src/Service.cs", 42)));
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true, maxRetries: 0), CancellationToken.None);

        var submission = submissions.Should().ContainSingle().Subject;
        submission.Comments.Should().BeEmpty();
        AssertNotices(submission.Body);
    }

    [Theory]
    [InlineData(NoLocationFindings)]
    [InlineData(OutsideDiffFindings)]
    public async Task ExecuteAsync_ReviewWithoutCommentsRefusedOnOwnPullRequest_BodyCarriesNoNotice(string findings)
    {
        var run = BuildRunWithFindings(findings, WorkspaceWithDiff(("src/Service.cs", 42)));
        CaptureSubmissions(rejectedWith: OwnPrRefusal);
        var bodyOnly = CaptureBodyOnlyReviews(ownPullRequest: true);

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true, maxRetries: 0), CancellationToken.None);

        bodyOnly.Select(r => r.Type).Should().Equal(PullRequestReviewType.RequestChanges, PullRequestReviewType.Comment);
        AssertNotices(bodyOnly[^1].Body);
        run.InlineCommentsDegraded.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_FollowUpSkipped_BodySaysSoAndNamesNoCount()
    {
        var run = BuildRunWithFindings();
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 1, withIssue: false), CancellationToken.None);

        AssertNotices(submissions.Should().ContainSingle().Subject.Body, skipped: true);
    }

    [Fact]
    public async Task ExecuteAsync_FollowUpSkippedAndReviewRefusedOnOwnPullRequest_FinalBodyNamesOnlyTheSkip()
    {
        var run = BuildRunWithFindings();
        CaptureSubmissions(rejectedWith: OwnPrRefusal);
        var bodyOnly = CaptureBodyOnlyReviews(ownPullRequest: true);

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildFollowUpContext(run, maxRetries: 1, withIssue: false), CancellationToken.None);

        bodyOnly.Select(r => r.Type).Should().Equal(PullRequestReviewType.RequestChanges, PullRequestReviewType.Comment);
        AssertNotices(bodyOnly[^1].Body, skipped: true);
    }

    [Fact]
    public async Task ExecuteAsync_FollowUpSkippedForOneAgent_BodyCountsTheCommentOfTheOther()
    {
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContextWithOneCommentAndOneSkippedFollowUp(), CancellationToken.None);

        var body = submissions.Should().ContainSingle().Subject.Body;
        AssertNotices(body, posted: 1, skipped: true);
        body.Should().Contain(PostedNotice(1) + Environment.NewLine + Environment.NewLine + SkippedNotice);
    }

    [Fact]
    public async Task ExecuteAsync_FollowUpSkippedAndSubmissionRejected_RetryBodyNamesBoth()
    {
        CaptureSubmissions(rejectedWith: "422 Validation Failed");
        var bodyOnly = CaptureBodyOnlyReviews();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContextWithOneCommentAndOneSkippedFollowUp(), CancellationToken.None);

        AssertNotices(bodyOnly.Should().ContainSingle().Subject.Body, failed: true, skipped: true);
    }

    [Fact]
    public async Task ExecuteAsync_OwnPullRequest_FinalCommentReviewNamesTheFailure()
    {
        var run = BuildRunWithFindings(LocatedFindings);
        CaptureSubmissions(rejectedWith: OwnPrRefusal);
        var bodyOnly = CaptureBodyOnlyReviews(ownPullRequest: true);

        var result = await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true), CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        bodyOnly.Select(r => r.Type).Should().Equal(PullRequestReviewType.RequestChanges, PullRequestReviewType.Comment);
        AssertNotices(bodyOnly[^1].Body, failed: true);
        AssertHoldsReview(bodyOnly[^1].Body, LocatedFindings);
    }

    [Theory]
    [InlineData(true, false)] // inline comments are switched off
    [InlineData(false, true)] // the provider does not support them
    public async Task ExecuteAsync_WithoutInlineComments_BodyCarriesNoNotice(bool supportsInline, bool inlineEnabled)
    {
        var run = BuildRunWithFindings(LocatedFindings);
        var bodyOnly = CaptureBodyOnlyReviews();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline, inlineEnabled), CancellationToken.None);

        var body = bodyOnly.Should().ContainSingle().Subject.Body;
        AssertHoldsReview(body, LocatedFindings);
        AssertNotices(body);
        // Only the provider without inline support gets the locations listed in the body.
        const string locationSection = "### 📍 Findings by Location";
        if (supportsInline)
        {
            body.Should().NotContain(locationSection);
        }
        else
        {
            body.Should().Contain(locationSection);
            body[body.IndexOf(locationSection, StringComparison.Ordinal)..].Should()
                .Contain("#### src/Service.cs").And.Contain("Line 42: SQL injection vulnerability");
        }
    }

    [Fact]
    public async Task ExecuteAsync_NoReviewerRan_BodyIsOnlyTheSkipReason()
    {
        var run = BuildRun();
        run.CodeReviewAgentsRun = Array.Empty<string>();
        run.CodeReviewSkipReason = "No reviewer matches the labels of this repository.";
        var submissions = CaptureSubmissions();

        await new PostReviewFindingsStep().ExecuteAsync(
            BuildContext(run, supportsInline: true, inlineEnabled: true), CancellationToken.None);

        submissions.Should().ContainSingle().Which.Body.Should()
            .Be($"{CommentMarkers.PrReview}\n{run.CodeReviewSkipReason}");
    }

    public void Dispose()
    {
        foreach (var workspace in _workspaces)
            Directory.Delete(workspace, recursive: true);
        foreach (var cts in _tokenSources)
            cts.Dispose();
        (_logger as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }
}
