using AwesomeAssertions;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Non-integration unit tests for <see cref="ReviewSnapshot"/> so the Sonar coverage run
/// includes the delta diff, previous findings, and failure/cleanup paths.
/// </summary>
public class ReviewSnapshotCoverageTests : IDisposable
{
    private readonly string _workspacePath;
    private readonly Serilog.ILogger _logger = Serilog.Core.Logger.None;

    public ReviewSnapshotCoverageTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"review-snapshot-cov-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CaptureAsync_IncludesUncommittedAndUntrackedWithoutTouchingRealIndex()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath);
        var before = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "base.txt"), "modified\n");
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "added.txt"), "new\n");
        var statusBefore = await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, "status --porcelain");

        var after = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        after.Should().NotBe(before);
        var tree = await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, $"ls-tree -r --name-only {after}");
        tree.Should().Contain("added.txt").And.Contain("base.txt");
        (await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, "status --porcelain")).Should().Be(statusBefore);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task CaptureAsync_ExcludesAgentAndBrainWithoutGitignore()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath, ignoreAgent: false);
        var before = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory));
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory, "x.txt"), "metadata\n");
        Directory.CreateDirectory(Path.Combine(_workspacePath, AgentWorkspacePaths.BrainDirectory));
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.BrainDirectory, "y.txt"), "brain\n");

        var after = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        after.Should().Be(before);
        var tree = await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, $"ls-tree -r --name-only {after}");
        tree.Should().NotContain(".agent/");
        tree.Should().NotContain(".brain/");
    }

    [Fact]
    public async Task CaptureAsync_RepositoryWithoutCommits_ReturnsNullLogsWarningAndCleansIndex()
    {
        await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, "init");
        var logger = new Mock<Serilog.ILogger>();

        var result = await ReviewSnapshot.CaptureAsync(_workspacePath, logger.Object, CancellationToken.None);

        result.Should().BeNull();
        logger.Verify(
            l => l.Warning(
                It.IsAny<InvalidOperationException>(),
                It.Is<string>(m => m.Contains("Pipeline review snapshot failed"))),
            Times.Once);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task CaptureAsync_BareGitDirectory_ReturnsNullLogsWarningAndCleansIndex()
    {
        Directory.CreateDirectory(Path.Combine(_workspacePath, ".git"));
        var logger = new Mock<Serilog.ILogger>();

        var result = await ReviewSnapshot.CaptureAsync(_workspacePath, logger.Object, CancellationToken.None);

        result.Should().BeNull();
        logger.Verify(
            l => l.Warning(
                It.IsAny<InvalidOperationException>(),
                It.Is<string>(m => m.Contains("Pipeline review snapshot failed"))),
            Times.Once);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task CaptureAsync_WhenGitAddFails_ReturnsNullAndLogsTheCause()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath);
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "base.txt"), "modified\n");
        // git add refuses a nested repository without a commit (exit code 128) and then adds nothing at all.
        var nested = Path.Combine(_workspacePath, "nested");
        Directory.CreateDirectory(nested);
        await ReviewSnapshotTestGit.RunGitAsync(nested, "init");
        var logger = new Mock<Serilog.ILogger>();

        var result = await ReviewSnapshot.CaptureAsync(_workspacePath, logger.Object, CancellationToken.None);

        result.Should().BeNull("the tree of HEAD would hide the change to base.txt");
        logger.Verify(
            l => l.Warning(
                It.Is<InvalidOperationException>(e => e.Message.Contains("exit code 128")),
                It.Is<string>(m => m.Contains("Pipeline review snapshot failed"))),
            Times.Once);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task CaptureAsync_Cancellation_PropagatesAndCleansIndex()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var logger = new Mock<Serilog.ILogger>();

        var act = () => ReviewSnapshot.CaptureAsync(_workspacePath, logger.Object, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task WriteDeltaDiffAsync_SameTree_ReturnsFalseWithoutWrites()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath);
        var tree = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        var wrote = await ReviewSnapshot.WriteDeltaDiffAsync(_workspacePath, tree!, tree!, CancellationToken.None);

        wrote.Should().BeFalse();
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffFilePath)).Should().BeFalse();
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffStatFilePath)).Should().BeFalse();
    }

    [Fact]
    public async Task WriteDeltaDiffAsync_DifferentTrees_CreatesMetadataAndWritesDiff()
    {
        await ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath);
        var fromTree = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "base.txt"), "later\n");
        var toTree = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        Directory.Delete(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory), recursive: true);

        var wrote = await ReviewSnapshot.WriteDeltaDiffAsync(_workspacePath, fromTree!, toTree!, CancellationToken.None);

        wrote.Should().BeTrue();
        var delta = await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffFilePath));
        delta.Should().Contain("+later");
        var stat = await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffStatFilePath));
        stat.Should().Contain("base.txt");
    }

    [Fact]
    public async Task KeepPreviousFindings_CopiesPerReviewerFilesAndNotConsolidated()
    {
        var metadata = Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory);
        Directory.CreateDirectory(metadata);
        await File.WriteAllTextAsync(Path.Combine(metadata, "review-findings-correctness.md"), "correctness");
        await File.WriteAllTextAsync(Path.Combine(metadata, "review-findings-security.md"), "security");
        await File.WriteAllTextAsync(Path.Combine(metadata, "review-findings.md"), "consolidated");
        var previous = Path.Combine(_workspacePath, AgentWorkspacePaths.PreviousReviewFindingsDirectory);
        Directory.CreateDirectory(previous);
        await File.WriteAllTextAsync(Path.Combine(previous, "stale.md"), "stale");

        ReviewSnapshot.KeepPreviousFindings(_workspacePath);

        Directory.GetFiles(previous).Select(Path.GetFileName)
            .Should().BeEquivalentTo("review-findings-correctness.md", "review-findings-security.md");
    }

    [Fact]
    public void KeepPreviousFindings_CreatesEmptyDirectoryWhenMetadataMissing()
    {
        ReviewSnapshot.KeepPreviousFindings(_workspacePath);

        var previous = Path.Combine(_workspacePath, AgentWorkspacePaths.PreviousReviewFindingsDirectory);
        Directory.Exists(previous).Should().BeTrue();
        Directory.GetFiles(previous).Should().BeEmpty();
    }
}
