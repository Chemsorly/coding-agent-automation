using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Tests for <see cref="GenerateReworkStep"/> (issue #4906). The mocked working tree and <c>HEAD</c> return the
/// "before" values until the agent has run and the "after" values from then on, so a read in the wrong place
/// changes the outcome.
/// </summary>
public sealed class GenerateReworkStepTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"generate-rework-{Guid.NewGuid():N}");
    private readonly Mock<IRepositoryProvider> _repo = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentPhaseExecutor> _agentExecution = new();
    private readonly List<IReadOnlyList<string>> _excluded = [];
    private string? _prompt;
    private bool _agentHasRun;
    private bool _agentResult = true;
    private (string Reason, FailureReason Category)? _agentFailure;
    private readonly List<string> _outputLines = [];
    private bool? _summaryExistedWhenTheAgentStarted;
    private IReadOnlyDictionary<string, string>? _filesBefore = Files(("src/A.cs", "a"));
    private IReadOnlyDictionary<string, string>? _filesAfter = Files(("src/A.cs", "a"));
    private string _headAfter = "sha-before";

    public GenerateReworkStepTests()
    {
        Directory.CreateDirectory(_workspace);
        _repo.Setup(r => r.BaseBranch).Returns("trunk");
        _repo.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _agentHasRun ? _headAfter : "sha-before");
        _repo.Setup(r => r.GetWorkingTreeFingerprintAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<WorkspacePath, IReadOnlyList<string>, CancellationToken>((_, excluded, _) => _excluded.Add(excluded))
            .ReturnsAsync(() => _agentHasRun ? _filesAfter : _filesBefore);
        _agentExecution.Setup(a => a.ExecuteCodeGenerationAsync(
                It.IsAny<AgentPhaseContext>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync((AgentPhaseContext phase, CancellationToken _, string? prompt) =>
            {
                if (_agentFailure is { } failure)
                    phase.ReportAgentFailure!(failure.Reason, failure.Category);
                _prompt = prompt;
                _summaryExistedWhenTheAgentStarted = File.Exists(SummaryFile);
                _agentHasRun = true;
                return _agentResult;
            });
        _callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>())).Callback<string>(_outputLines.Add);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    private string SummaryFile => Path.Combine(_workspace, ".agent", "rework-summary.md");

    private static IReadOnlyDictionary<string, string> Files(params (string Path, string Hash)[] files) =>
        files.ToDictionary(f => f.Path, f => f.Hash);

    [Fact]
    public async Task RunsTheAgentWithTheReworkPrompt_ForTheTargetBranch()
    {
        await new GenerateReworkStep().ExecuteAsync(BuildContext(targetBranch: "release/2.0"), CancellationToken.None);

        _prompt.Should().Be(PromptBuilder.BuildPullRequestReworkPrompt("release/2.0"));
        _prompt.Should().Contain("git diff origin/release/2.0...HEAD");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task WithoutATargetBranch_ThePromptNamesTheBaseBranch(string? targetBranch)
    {
        await new GenerateReworkStep().ExecuteAsync(BuildContext(targetBranch: targetBranch), CancellationToken.None);

        _prompt.Should().Contain("git diff origin/trunk...HEAD");
    }

    [Fact]
    public async Task SetsReworkStartShaToTheHeadBeforeTheAgent()
    {
        _headAfter = "sha-after";
        var context = BuildContext();

        await new GenerateReworkStep().ExecuteAsync(context, CancellationToken.None);

        context.Run.ReworkStartSha.Should().Be("sha-before");
    }

    [Fact]
    public async Task DeletesTheSummaryOfAnEarlierRun_BeforeTheAgentRuns()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SummaryFile)!);
        await File.WriteAllTextAsync(SummaryFile, "summary of an earlier run");

        await new GenerateReworkStep().ExecuteAsync(BuildContext(), CancellationToken.None);

        _summaryExistedWhenTheAgentStarted.Should().BeFalse();
    }

    [Fact]
    public async Task UnchangedTree_FinalizesOnceAsSucceededAndStops()
    {
        using var cts = new CancellationTokenSource();
        var context = BuildContext();

        var result = await new GenerateReworkStep().ExecuteAsync(context, cts.Token);

        result.Should().Be(StepResult.Stop);
        _agentHasRun.Should().BeTrue();
        _callbacks.Verify(c => c.FinalizePullRequest(context.Run, false, cts.Token), Times.Once);
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
        context.Run.FailureReason.Should().BeNull("finalization words a run that changed nothing");
        context.Run.FailureCategory.Should().BeNull();
        _outputLines.Should().Equal(
            "⚙️ Making the changes the pull request's comments ask for...",
            "ℹ️ The agent changed nothing — no quality gates and no push");
    }

    [Fact]
    public async Task UnchangedTreeAfterAFailedAgentCall_FinalizesAsFailedWithTheAgentsError()
    {
        using var cts = new CancellationTokenSource();
        _agentFailure = ("Agent exited with code 7", FailureReason.ExitCodeFailure);
        var context = BuildContext();
        (string? Reason, FailureReason? Category) atFinalization = default;
        _callbacks.Setup(c => c.FinalizePullRequest(context.Run, true, cts.Token))
            .Callback(() => atFinalization = (context.Run.FailureReason, context.Run.FailureCategory))
            .Returns(Task.CompletedTask);

        var result = await new GenerateReworkStep().ExecuteAsync(context, cts.Token);

        result.Should().Be(StepResult.Stop);
        _callbacks.Verify(c => c.FinalizePullRequest(context.Run, true, cts.Token), Times.Once);
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
        atFinalization.Should().Be(("Agent exited with code 7", FailureReason.ExitCodeFailure),
            "finalization posts and keeps the reason that is already set");
        _outputLines.Should().Equal(
            "⚙️ Making the changes the pull request's comments ask for...",
            "❌ The agent call failed — no quality gates and no push");
    }

    [Theory]
    [InlineData("b", "sha-before")] // a file has other content
    [InlineData("a", "sha-after")] // the agent committed
    public async Task ChangedTreeAfterAFailedAgentCall_ContinuesWithoutAFailureReason(string hashAfter, string headAfter)
    {
        _agentFailure = ("Code generation failed: connection reset", FailureReason.InfrastructureFailure);
        _filesAfter = Files(("src/A.cs", hashAfter));
        _headAfter = headAfter;
        var context = BuildContext();

        var result = await new GenerateReworkStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        context.Run.FailureReason.Should().BeNull("a later quality gate reason must not be hidden");
        context.Run.FailureCategory.Should().BeNull();
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    public static TheoryData<string, bool> ChangedCases => new()
    {
        { "the fingerprint before is unknown", true },
        { "the fingerprint after is unknown", true },
        { "a file has other content", true },
        { "a file is new", true },
        { "the agent committed: same files, HEAD moved", true }
    };

    [Theory]
    [MemberData(nameof(ChangedCases))]
    public async Task ChangedTree_ContinuesWithoutFinalizing(string scenario, bool _)
    {
        switch (scenario)
        {
            case "the fingerprint before is unknown": _filesBefore = null; break;
            case "the fingerprint after is unknown": _filesAfter = null; break;
            case "a file has other content": _filesAfter = Files(("src/A.cs", "b")); break;
            case "a file is new": _filesAfter = Files(("src/A.cs", "a"), ("src/B.cs", "b")); break;
            default: _headAfter = "sha-after"; break;
        }

        var result = await new GenerateReworkStep().ExecuteAsync(BuildContext(), CancellationToken.None);

        result.Should().Be(StepResult.Continue, scenario);
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task WhenTheAgentStageFails_StopsWithoutFinalizing()
    {
        _agentResult = false;

        var result = await new GenerateReworkStep().ExecuteAsync(BuildContext(), CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(new string[0], new[] { ".agent", ".brain" })]
    [InlineData(new[] { "secrets/" }, new[] { ".agent", ".brain", "secrets/" })]
    public async Task ComparesTheTreeWithoutMetadataAndBlacklistedPaths(string[] blacklisted, string[] expected)
    {
        var context = BuildContext(blacklisted: blacklisted);

        await new GenerateReworkStep().ExecuteAsync(context, CancellationToken.None);

        _excluded.Should().HaveCount(2, "the tree is read before and after the agent");
        _excluded[0].Should().Equal(expected);
        _excluded[1].Should().Equal(expected);
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData("b", true)]
    public async Task RecordsASpanSayingWhetherTheAgentChangedSomething(string hashAfter, bool changed)
    {
        using var spans = new PipelineSpanRecorder();
        _filesAfter = Files(("src/A.cs", hashAfter));
        var context = BuildContext(runId: Guid.NewGuid().ToString());

        await new GenerateReworkStep().ExecuteAsync(context, CancellationToken.None);

        var span = spans.Single("GenerateRework", context.Run.RunId);
        span.GetTagItem("pipeline.issue").Should().Be(context.Run.IssueIdentifier);
        span.GetTagItem("pipeline.rework.changed").Should().Be(changed);
        span.GetTagItem("pipeline.project_id").Should().Be("project-1");
    }

    [Fact]
    public void StepName_IsGenerateRework() => new GenerateReworkStep().StepName.Should().Be("GenerateRework");

    private PipelineStepContext BuildContext(
        string? targetBranch = "develop", string[]? blacklisted = null, string runId = "generate-rework-test")
    {
        var run = new PipelineRun
        {
            RunId = runId,
            ProjectId = "project-1",
            IssueIdentifier = "61",
            IssueTitle = "Add caching",
            IssueProviderConfigId = "rp-1",
            RepoProviderConfigId = "rp-1",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Rework,
            WorkspacePath = _workspace,
            ReviewPrTargetBranch = targetBranch
        };

        var config = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = "/tmp",
            PipelineInjectedPaths = ["CLAUDE.md"]
        };
        if (blacklisted is not null)
            config = config with { BlacklistedPaths = blacklisted };

        return new PipelineStepContext
        {
            Run = run,
            Config = config,
            RepoProvider = _repo.Object,
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = _agentExecution.Object,
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(Mock.Of<Serilog.ILogger>()),
            Logger = Mock.Of<Serilog.ILogger>(),
            Issue = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "61",
                Title = "Add caching",
                Description = "",
                Labels = []
            },
            ParsedIssue = new ParsedIssue { AcceptanceCriteria = [], RequirementsSection = "" }
        };
    }
}
