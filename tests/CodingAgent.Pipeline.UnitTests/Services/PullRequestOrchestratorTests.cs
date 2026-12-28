using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

public class PullRequestOrchestratorTests
{
    private readonly Mock<IRepositoryProvider> _mockRepo = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly PullRequestOrchestrator _sut;

    public PullRequestOrchestratorTests()
    {
        _sut = new PullRequestOrchestrator(_mockLogger.Object);

        // Default happy-path setup
        _mockRepo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        _mockRepo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepo.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockRepo.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        _mockRepo.Setup(r => r.BaseBranch).Returns("main");
        _mockRepo.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #42");
    }

    // ── No commits ahead → early return ──

    [Fact]
    public async Task CreatePullRequest_NoCommitsAhead_ReturnsNull()
    {
        _mockRepo.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = CreateRun(),
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        result.Should().BeNull();
        _mockRepo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Happy path — new PR ──

    [Fact]
    public async Task CreatePullRequest_HappyPath_CreatesPrAndSetsRunState()
    {
        var run = CreateRun();

        var result = await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        result.Should().Be("https://github.com/org/repo/pull/99");
        run.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/99");
        run.PullRequestNumber.Should().Be("99");
        run.CompletedAt.Should().NotBeNull();
        run.IsDraftPr.Should().BeFalse();
    }

    [Fact]
    public async Task CreatePullRequest_MasksSecretsInTheBody()
    {
        PullRequestInfo? capturedInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        var run = CreateRun();
        run.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Summary = "ok",
            Criteria = [new CriterionResult
            {
                Criterion = "Read the token canary-secret-7f3a from config",
                Status = CriterionStatus.Compliant,
                Evidence = "canary-secret-7f3a found"
            }]
        };

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig(),
                Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" }
            },
            ct: CancellationToken.None);

        capturedInfo.Should().NotBeNull();
        capturedInfo!.Body.Should().NotContain("canary-secret-7f3a");
        capturedInfo.Body.Should().Contain("***");
    }

    [Fact]
    public async Task FinalizePullRequest_MasksSecretsInTheBody()
    {
        string? finalizedBody = null;
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string?, bool?, CancellationToken>((_, body, _, _) => finalizedBody = body)
            .Returns(Task.CompletedTask);

        var finalizeRun = CreateRun();
        finalizeRun.PullRequestNumber = "55";
        finalizeRun.PullRequestUrl = "https://github.com/org/repo/pull/55";
        finalizeRun.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Summary = "ok",
            Criteria =
            [
                new CriterionResult
                {
                    Criterion = "Read the token canary-secret-7f3a from config",
                    Status = CriterionStatus.Compliant,
                    Evidence = "canary-secret-7f3a found"
                }
            ]
        };

        await _sut.FinalizePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = finalizeRun,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig(),
                Secrets = new Dictionary<string, string> { ["API_TOKEN"] = "canary-secret-7f3a" }
            },
            CancellationToken.None);

        finalizedBody.Should().NotBeNull();
        finalizedBody.Should().NotContain("canary-secret-7f3a");
        finalizedBody.Should().Contain("***");
    }

    [Fact]
    public async Task CreatePullRequest_WhenRunHasCommitType_ShouldUseItInTitleAndCommit()
    {
        var run = CreateRun();
        run.CommitType = ConventionalCommitTypes.Refactor;

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        _mockRepo.Verify(r => r.CreatePullRequestAsync(
            It.Is<PullRequestInfo>(p => p.Title == "refactor: Test Issue (#42)"), It.IsAny<CancellationToken>()), Times.Once);
        _mockRepo.Verify(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(),
            It.Is<string>(m => m.StartsWith("refactor: Test Issue (#42)", StringComparison.Ordinal)),
            It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()), Times.Once);
    }

    [Fact]
    public async Task CreateDraftPr_WhenRunHasCommitType_ShouldUseItInTitle()
    {
        var run = CreateRun();
        run.CommitType = ConventionalCommitTypes.Test;

        await _sut.CreateDraftPrIfNotExistsAsync(run, _mockRepo.Object, CancellationToken.None);

        _mockRepo.Verify(r => r.CreatePullRequestAsync(
            It.Is<PullRequestInfo>(p => p.Title == "test: Test Issue (#42)"), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Happy path — draft PR ──

    [Fact]
    public async Task CreatePullRequest_Draft_SetsDraftFlag()
    {
        PullRequestInfo? capturedInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        var run = CreateRun();
        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = true,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        capturedInfo!.IsDraft.Should().BeTrue();
        run.IsDraftPr.Should().BeTrue();
    }

    // ── Push failure propagates ──

    [Fact]
    public async Task CreatePullRequest_PushFails_ExceptionPropagates()
    {
        _mockRepo.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("permission denied"));

        var act = () => _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = CreateRun(),
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("permission denied");
    }

    // ── Blacklisted files detected → recorded on run ──

    [Fact]
    public async Task CreatePullRequest_BlacklistedFiles_RecordsOnRun()
    {
        var blacklisted = new List<string> { ".github/workflows/ci.yml", ".agent/config.json" };
        _mockRepo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(blacklisted.AsReadOnly());

        var run = CreateRun();
        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        run.BlacklistedFilesDetected.Should().Contain(".github/workflows/ci.yml");
        run.BlacklistedFilesDetected.Should().Contain(".agent/config.json");
    }

    // ── Blacklisted files → PR body no longer includes blacklist section ──

    [Fact]
    public async Task CreatePullRequest_BlacklistedFiles_NotIncludedInPrBody()
    {
        var blacklisted = new List<string> { ".github/workflows/ci.yml" };
        _mockRepo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(blacklisted.AsReadOnly());

        PullRequestInfo? capturedInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        var run = CreateRun();
        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        capturedInfo!.Body.Should().NotContain("## ⚠️ Blacklisted Files Excluded");
    }

    // ── PR body smoke test — issue context is always present ──

    [Fact]
    public async Task CreatePullRequest_Always_ContainsIssueContextSection()
    {
        PullRequestInfo? capturedInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        var run = CreateRun();

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        capturedInfo!.Body.Should().Contain("## Issue Context");
    }

    // ── Rework path — updates existing PR ──

    [Fact]
    public async Task CreatePullRequest_Rework_CallsUpdateInsteadOfCreate()
    {
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        run.PullRequestUrl = "https://github.com/org/repo/pull/55";
        run.PullRequestNumber = "55";

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            isRework: true,
            ct: CancellationToken.None);

        // After #2735: mark-ready is deferred to RunPostPrSequenceAsync; orchestrator passes null (no state change)
        _mockRepo.Verify(r => r.UpdatePullRequestAsync(55, It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()), Times.Once);
        _mockRepo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Rework path — passes null markReady (not draft) ──

    [Fact]
    public async Task CreatePullRequest_ReworkNotDraft_PassesNullMarkReady()
    {
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        run.PullRequestUrl = "https://github.com/org/repo/pull/55";
        run.PullRequestNumber = "55";

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            isRework: true,
            ct: CancellationToken.None);

        // After #2735: mark-ready is deferred to RunPostPrSequenceAsync; orchestrator must NOT pass true
        _mockRepo.Verify(r => r.UpdatePullRequestAsync(55, It.IsAny<string>(), (bool?)null, It.IsAny<CancellationToken>()), Times.Once);
        _mockRepo.Verify(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── FinalizePullRequestAsync — no PR number → returns null ──

    [Fact]
    public async Task FinalizePullRequest_NoPrNumber_ReturnsNull()
    {
        var run = CreateRun();
        // PullRequestNumber is null by default

        var result = await _sut.FinalizePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            CancellationToken.None);

        result.Should().BeNull();
        _mockRepo.Verify(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── PR body characterization tests — guard behavioral equivalence across both paths ──

    [Fact]
    public async Task CreatePullRequest_PrBodyContainsExpectedFields()
    {
        PullRequestInfo? capturedInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        var run = CreateRun();

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);
        // TODO: [WARNING] Both `issue` and `issueComments` are null here, so issueTitle falls back to run.IssueTitle
        // ("Test Issue"). The `issue?.Title ?? run.IssueTitle` branch in BuildPrBodyAsync where a real IssueDetail
        // with a *different* title takes precedence over the run title is not exercised. Add a complementary test
        // that passes a non-null IssueDetail with a distinct title to confirm issue title wins.

        capturedInfo!.Body.Should().Contain("#42");
        capturedInfo.Body.Should().Contain("Closes #42");
        run.PullRequestBody.Should().Be(capturedInfo.Body);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(0, false)]
    public async Task CreatePullRequest_PrBodyNotesQualityGateFixAttempts(int retryCount, bool expectNote)
    {
        var run = CreateRun();
        run.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Criteria = [new CriterionResult { Criterion = "Feature works", Status = CriterionStatus.Compliant, Evidence = "Tests pass" }],
            Summary = "1 of 1 criteria addressed."
        };
        run.RetryCount = retryCount;

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        var body = run.PullRequestBody!;
        body.Should().Contain("## Acceptance Criteria Compliance");
        if (expectNote)
        {
            body.Should().Contain($"before the quality-gate fixes ({retryCount} attempt(s))");
            body.IndexOf("before the quality-gate fixes", StringComparison.Ordinal)
                .Should().BeGreaterThan(body.IndexOf("## Acceptance Criteria Compliance", StringComparison.Ordinal));
        }
        else
        {
            body.Should().NotContain("before the quality-gate fixes");
        }
    }

    [Theory]
    [InlineData(2, 2, 0)]
    [InlineData(3, 2, 1)]
    [InlineData(2, 0, 2)]
    public async Task CreatePullRequest_PrBodyNotesOnlyFixAttemptsNoReviewCovered(int retryCount, int reviewed, int expected)
    {
        var run = CreateRun();
        run.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
        {
            Criteria = [new CriterionResult { Criterion = "Feature works", Status = CriterionStatus.Compliant, Evidence = "Tests pass" }],
            Summary = "1 of 1 criteria addressed."
        };
        run.RetryCount = retryCount;
        run.ReviewedFixAttempts = reviewed;

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        var body = run.PullRequestBody!;
        body.Should().Contain("## Acceptance Criteria Compliance");
        if (expected == 0)
        {
            body.Should().NotContain("before the quality-gate fixes");
        }
        else
        {
            body.Should().Contain($"before the quality-gate fixes ({expected} attempt(s))");
        }
    }

    [Fact]
    public async Task FinalizePullRequest_PrBodyContainsExpectedFields()
    {
        string? capturedBody = null;
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        run.PullRequestNumber = "55";
        run.PullRequestUrl = "https://github.com/org/repo/pull/55";

        await _sut.FinalizePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody!.Should().Contain("#42");
        capturedBody.Should().Contain("Closes #42");
        run.PullRequestBody.Should().Be(capturedBody);
    }

    [Fact]
    public async Task FinalizePullRequest_WhenRunReportedCost_ShouldShowItInTheBody()
    {
        string? capturedBody = null;
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        run.PullRequestNumber = "55";
        run.PullRequestUrl = "https://github.com/org/repo/pull/55";
        run.TotalCost = 2.5m;
        run.Metrics.PhaseBreakdown["codegen"] = new PhaseUsage(100, 2.5m) { BillingMode = AgentBillingModes.Subscription };

        await _sut.FinalizePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = null,
                IssueComments = null,
                Config = CreateConfig()
            },
            CancellationToken.None);

        capturedBody.Should().Contain("Cost so far: ≈ $2.50");
    }

    [Fact]
    public async Task CreateAndFinalize_SameInputs_ProduceIdenticalBodies()
    {
        // Capture body from CreatePullRequestAsync (new-PR path)
        PullRequestInfo? capturedPrInfo = null;
        _mockRepo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => capturedPrInfo = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");

        // Capture body from FinalizePullRequestAsync
        string? capturedFinalizeBody = null;
        _mockRepo.Setup(r => r.UpdatePullRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, bool?, CancellationToken>((_, body, _, _) => capturedFinalizeBody = body)
            .Returns(Task.CompletedTask);

        var issue = new IssueDetail { IsAuthorVerified = true, Title = "My Issue", Identifier = "42", Description = "", Labels = [] };

        // Run CreatePullRequestAsync
        var createRun = CreateRun();
        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = createRun,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = issue,
                IssueComments = null,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        // Run FinalizePullRequestAsync with identical inputs
        var finalizeRun = CreateRun();
        finalizeRun.PullRequestNumber = "88";
        finalizeRun.PullRequestUrl = "https://github.com/org/repo/pull/88";
        await _sut.FinalizePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = finalizeRun,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Issue = issue,
                IssueComments = null,
                Config = CreateConfig()
            },
            CancellationToken.None);

        capturedPrInfo!.Body.Should().Be(capturedFinalizeBody);
        // TODO: [WARNING] This test uses two separate PipelineRun instances with different PullRequestNumber/PullRequestUrl
        // values. If BuildPrBodyAsync or a downstream helper ever incorporates the existing PR number/URL, or if
        // BlacklistedFilesDetected is populated differently between the create and finalize execution paths, the two bodies
        // could legitimately differ and trigger a false failure. Consider extracting BuildPrBodyAsync into a standalone
        // unit test that calls the helper directly with identical inputs, rather than going through the full orchestrator
        // paths which carry per-run side effects.
        // Additionally, run.PullRequestBody is not asserted on either run here — the individual path tests do check it,
        // but this equivalence test does not confirm consistent run state updates in both paths.
    }

    // ── CreateDraftPrIfNotExistsAsync — PR already exists → skip ──

    [Fact]
    public async Task CreateDraftPrIfNotExists_LinkedPrSet_SkipsCreation()
    {
        var run = CreateRun();
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 10,
            BranchName = "feature/x",
            Url = "https://github.com/org/repo/pull/10",
            IsDraft = false
        };

        var result = await _sut.CreateDraftPrIfNotExistsAsync(run, _mockRepo.Object, CancellationToken.None);

        result.Should().Be("https://github.com/org/repo/pull/10");
        _mockRepo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateDraftPrIfNotExists_PrUrlSet_SkipsCreation()
    {
        var run = CreateRun();
        run.PullRequestUrl = "https://github.com/org/repo/pull/20";

        var result = await _sut.CreateDraftPrIfNotExistsAsync(run, _mockRepo.Object, CancellationToken.None);

        result.Should().Be("https://github.com/org/repo/pull/20");
        _mockRepo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Issue in another repository than the code repository (#4985) ──

    [Fact]
    public async Task CreatePullRequest_IssueInAnotherRepository_BodyHasNoBareClosingReference()
    {
        // A real GitHub provider for acme/app formats the close line; the tracker is acme/issues.
        await using var github = new GitHubRepositoryProvider(
            new GitHubConnectionInfo("https://api.github.com", "acme", "app"), "token", "main");
        IRepositoryProvider provider = github;
        _mockRepo.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>()))
            .Returns((IssueIdentifier id, string? url) => provider.FormatCloseReference(id, url));
        var run = CreateRun("12");
        run.IssueUrl = "https://github.com/acme/issues/issues/12";

        await _sut.CreatePullRequestAsync(
            new PullRequestPublishRequest
            {
                Run = run,
                IsDraft = false,
                RepoProvider = _mockRepo.Object,
                Config = CreateConfig()
            },
            ct: CancellationToken.None);

        var bareReferences = new HashSet<string>(StringComparer.Ordinal);
        IssueReferenceParser.ParseAllClosingKeywords(run.PullRequestBody, bareReferences);
        bareReferences.Should().BeEmpty("a bare number closes an issue of the code repository");
        run.PullRequestBody.Should().Contain("Closes acme/issues#12");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishPullRequest_EachCallSite_PassesIdentifierAndIssueUrlToCloseReference(bool finalize)
    {
        var run = CreateRun("12");
        run.IssueUrl = "https://github.com/acme/issues/issues/12";
        run.PullRequestNumber = finalize ? "99" : null;
        _mockRepo.Setup(r => r.FormatCloseReference("12", run.IssueUrl)).Returns("Closes acme/issues#12");
        var request = new PullRequestPublishRequest
        {
            Run = run,
            IsDraft = false,
            RepoProvider = _mockRepo.Object,
            Config = CreateConfig()
        };

        if (finalize)
            await _sut.FinalizePullRequestAsync(request, CancellationToken.None);
        else
            await _sut.CreatePullRequestAsync(request, ct: CancellationToken.None);

        _mockRepo.Verify(r => r.FormatCloseReference("12", run.IssueUrl), Times.Once);
        run.PullRequestBody.Should().Contain("Closes acme/issues#12");
    }

    // ── CommitAndPushReworkAsync (issue #4906) ──

    [Fact]
    public async Task CommitAndPushRework_BlacklistedFiles_AreRecordedOnTheRun()
    {
        _mockRepo.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(["secrets/key.pem"]);
        var run = CreateRun();

        await _sut.CommitAndPushReworkAsync(run, _mockRepo.Object, CreateConfig(), CancellationToken.None);

        run.BlacklistedFilesDetected.Should().Equal("secrets/key.pem");
    }

    [Fact]
    public async Task CommitAndPushRework_WithoutARunProviderOrConfiguration_Throws()
    {
        var noRun = () => _sut.CommitAndPushReworkAsync(null!, _mockRepo.Object, CreateConfig(), CancellationToken.None);
        var noProvider = () => _sut.CommitAndPushReworkAsync(CreateRun(), null!, CreateConfig(), CancellationToken.None);
        var noConfig = () => _sut.CommitAndPushReworkAsync(CreateRun(), _mockRepo.Object, null!, CancellationToken.None);

        (await noRun.Should().ThrowAsync<ArgumentNullException>()).WithParameterName("run");
        (await noProvider.Should().ThrowAsync<ArgumentNullException>()).WithParameterName("repoProvider");
        (await noConfig.Should().ThrowAsync<ArgumentNullException>()).WithParameterName("config");
        _mockRepo.Verify(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Helpers ──

    private static PipelineRun CreateRun(string issueIdentifier = "42") => new()
    {
        RunId = "test-run-pr",
        IssueIdentifier = issueIdentifier,
        IssueTitle = "Test Issue",
        IssueProviderConfigId = "ip-1",
        RepoProviderConfigId = "rp-1",
        WorkspacePath = "/tmp/workspace",
        BranchName = "feature/auto-42-test"
    };

    private static PipelineConfiguration CreateConfig() => new()
    {
        AgentTimeout = TimeSpan.FromMinutes(10),
        MaxRetries = 0
    };
}
