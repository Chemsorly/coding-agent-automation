using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Non-integration unit tests for the diff-base branch selection and validation in
/// <see cref="AgentPhaseExecutor.PreComputeDiffArtifactsAsync"/>. These run without the
/// Integration trait so the Sonar coverage run includes the changed branches.
/// </summary>
public class PreComputeDiffArtifactsBranchSelectionTests : IDisposable
{
    private readonly string _workspacePath;
    private readonly List<LogEvent> _events = new();

    public PreComputeDiffArtifactsBranchSelectionTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"diff-branch-selection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation, "", "master", "master", false)]
    [InlineData(PipelineRunType.Review, "main", "develop", "main", false)]
    [InlineData(PipelineRunType.Review, "", "develop", "develop", false)]
    [InlineData(PipelineRunType.Implementation, "", "", "main", true)]
    [InlineData(PipelineRunType.Implementation, "", "--output=x", "main", true)]
    [InlineData(PipelineRunType.Implementation, "", "-foo", "main", true)]
    [InlineData(PipelineRunType.Implementation, "", "bad branch", "main", true)]
    [InlineData(PipelineRunType.Review, "-bad", "main", "main", true)]
    [InlineData(PipelineRunType.Review, "bad branch", "main", "main", true)]
    public async Task PreComputeDiffArtifacts_SelectsExpectedOriginBranchAndValidatesInput(
        PipelineRunType runType, string reviewTargetBranch, string baseBranch,
        string expectedOriginBranch, bool expectWarning)
    {
        await InitGitRepoAsync();
        await GitProcessRunner.RunAsync(
            _workspacePath, $"update-ref refs/remotes/origin/{expectedOriginBranch} HEAD", CancellationToken.None);
        if (expectedOriginBranch != "main")
            await GitProcessRunner.RunAsync(
                _workspacePath, "update-ref -d refs/remotes/origin/main", CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "newfile.txt"), "hello world\n");

        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = _workspacePath,
            RunType = runType,
            ReviewPrTargetBranch = reviewTargetBranch,
            BaseBranch = baseBranch
        };

        await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, CreateLogger(), CancellationToken.None);

        var diffStat = await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.DiffStatFilePath));
        diffStat.Should().Contain("newfile.txt");
        _events.Count(e => e.Level == LogEventLevel.Warning).Should().Be(expectWarning ? 1 : 0);
    }

    [Fact]
    public async Task PreComputeDiffArtifacts_NullBaseBranch_FallsBackToOriginMain()
    {
        await InitGitRepoAsync();
        await GitProcessRunner.RunAsync(
            _workspacePath, "update-ref refs/remotes/origin/main HEAD", CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "newfile.txt"), "hello world\n");

        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = _workspacePath
        };
        run.BaseBranch = null!;

        await AgentPhaseExecutor.PreComputeDiffArtifactsAsync(run, CreateLogger(), CancellationToken.None);

        var diffStat = await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.DiffStatFilePath));
        diffStat.Should().Contain("newfile.txt");
        _events.Count(e => e.Level == LogEventLevel.Warning).Should().Be(1);
    }

    private async Task InitGitRepoAsync()
    {
        await GitProcessRunner.RunAsync(_workspacePath, "init", CancellationToken.None);
        await GitProcessRunner.RunAsync(_workspacePath, "config user.email \"test@test.com\"", CancellationToken.None);
        await GitProcessRunner.RunAsync(_workspacePath, "config user.name \"Test\"", CancellationToken.None);
        File.WriteAllText(Path.Combine(_workspacePath, "README.md"), "init\n");
        await GitProcessRunner.RunAsync(_workspacePath, "add .", CancellationToken.None);
        await GitProcessRunner.RunAsync(_workspacePath, "commit -m \"initial\"", CancellationToken.None);
    }

    private Serilog.ILogger CreateLogger()
        => new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new CapturingSink(_events))
            .CreateLogger();

    private sealed class CapturingSink(List<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent) => events.Add(logEvent);
    }
}
