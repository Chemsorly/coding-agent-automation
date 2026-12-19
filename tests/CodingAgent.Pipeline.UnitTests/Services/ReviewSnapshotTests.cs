using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Integration tests for <see cref="ReviewSnapshot"/> using real temporary git repositories.
/// </summary>
[Trait("Category", "Integration")]
public class ReviewSnapshotTests : IDisposable
{
    private readonly string _workspacePath;
    private readonly Serilog.ILogger _logger = Serilog.Core.Logger.None;

    public ReviewSnapshotTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"review-snapshot-test-{Guid.NewGuid():N}");
        ReviewSnapshotTestGit.InitGitRepoAsync(_workspacePath).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task CaptureAsync_ReturnsNull_WhenNotAGitRepository()
    {
        var plainDirectory = Path.Combine(_workspacePath, "not-a-git-repo");
        Directory.CreateDirectory(plainDirectory);

        var result = await ReviewSnapshot.CaptureAsync(plainDirectory, _logger, CancellationToken.None);

        result.Should().BeNull();
        File.Exists(Path.Combine(plainDirectory, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    [Fact]
    public async Task CaptureAsync_SameTree_WhenNothingChanged()
    {
        var first = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        var second = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        first.Should().NotBeNull();
        first!.Length.Should().Be(40);
        first.All(Uri.IsHexDigit).Should().BeTrue();
        second.Should().Be(first);
    }

    [Fact]
    public async Task CaptureAsync_SeesUncommittedAndUntrackedChanges()
    {
        var before = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "base.txt"), "edited\n");
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "untracked.txt"), "new file\n");
        var statusBefore = await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, "status --porcelain");

        var after = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        after.Should().NotBeNull();
        after.Should().NotBe(before);
        var statusAfter = await ReviewSnapshotTestGit.RunGitAsync(_workspacePath, "status --porcelain");
        statusAfter.Should().Be(statusBefore);
        File.Exists(Path.Combine(_workspacePath, AgentWorkspacePaths.ReviewSnapshotIndexPath)).Should().BeFalse();
    }

    // NOTE [WARNING]: CaptureAsync_IgnoresAgentDirectory runs in a repo initialized with ignoreAgent:true, so
    // `.gitignore` already ignores `.agent/`; removing the explicit `:(exclude)` pathspecs would leave this named
    // test green. It does not exercise the exclude behavior it is named for (only
    // ReviewSnapshotCoverageTests.CaptureAsync_ExcludesAgentAndBrainWithoutGitignore does).
    [Fact]
    public async Task CaptureAsync_IgnoresAgentDirectory()
    {
        var before = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory));
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.MetadataDirectory, "x.txt"), "metadata\n");

        var after = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        after.Should().Be(before);
    }

    [Fact]
    public async Task WriteDeltaDiffAsync_WritesOnlyTheLaterChange()
    {
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "untouched.txt"), "unchanged content\n");
        var fromTree = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_workspacePath, "base.txt"), "changed line\n");
        var toTree = await ReviewSnapshot.CaptureAsync(_workspacePath, _logger, CancellationToken.None);

        var wrote = await ReviewSnapshot.WriteDeltaDiffAsync(_workspacePath, fromTree!, toTree!, CancellationToken.None);

        wrote.Should().BeTrue();
        var deltaDiffPath = Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffFilePath);
        var deltaStatPath = Path.Combine(_workspacePath, AgentWorkspacePaths.DeltaDiffStatFilePath);
        var delta = await File.ReadAllTextAsync(deltaDiffPath);
        delta.Should().Contain("changed line");
        delta.Should().NotContain("unchanged content");
        (await File.ReadAllTextAsync(deltaStatPath)).Should().Contain("base.txt");

        File.Delete(deltaDiffPath);
        File.Delete(deltaStatPath);
        var sameTree = await ReviewSnapshot.WriteDeltaDiffAsync(_workspacePath, toTree!, toTree!, CancellationToken.None);
        sameTree.Should().BeFalse();
        File.Exists(deltaDiffPath).Should().BeFalse();
        File.Exists(deltaStatPath).Should().BeFalse();
    }

    // NOTE [WARNING]: KeepPreviousFindings_CopiesPerReviewerFiles duplicates the arrange/act/assert body of
    // ReviewSnapshotCoverageTests.cs:144 almost verbatim (setup of metadata, previous findings dir and stale
    // file, KeepPreviousFindings call, equivalent-to assertion), and the capture/delta tests overlap similarly.
    // Share seeding/assertion helpers between the two classes to avoid duplicated test logic and Sonar
    // duplication findings.
    [Fact]
    public async Task KeepPreviousFindings_CopiesPerReviewerFiles()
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
        (await File.ReadAllTextAsync(Path.Combine(previous, "review-findings-correctness.md"))).Should().Be("correctness");
    }
}

internal static class ReviewSnapshotTestGit
{
    public static async Task InitGitRepoAsync(string workspace, bool ignoreAgent = true)
    {
        Directory.CreateDirectory(workspace);
        await RunGitAsync(workspace, "init");
        await RunGitAsync(workspace, "config user.email \"test@test.com\"");
        await RunGitAsync(workspace, "config user.name \"Test\"");
        if (ignoreAgent)
            await File.WriteAllTextAsync(Path.Combine(workspace, ".gitignore"), ".agent/\n");
        await File.WriteAllTextAsync(Path.Combine(workspace, "base.txt"), "original\n");
        await RunGitAsync(workspace, "add .");
        await RunGitAsync(workspace, "commit -m \"initial\"");
    }

    public static Task<string> RunGitAsync(string workspace, string arguments)
        => GitProcessRunner.RunAsync(workspace, arguments, CancellationToken.None);
}
