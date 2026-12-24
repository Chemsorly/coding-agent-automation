using AwesomeAssertions;
using Serilog;
using Serilog.Events;
using Serilog.Core;
using CodingAgent.Infrastructure.Git;

namespace CodingAgent.Infrastructure.UnitTests.Git;

/// <summary>
/// Verifies that logging is emitted before throw statements in RepositoryGitOperations.
/// Covers: CheckoutRemoteBranch, CommitAll (no changes), Push error, MergeFromBase (base branch not found).
/// </summary>
[Collection("StaticLogger")]
public class RepositoryGitOperationsThrowLoggingTests : IDisposable
{
    private readonly CollectingSink _sink;
    private readonly ILogger _previousLogger;
    private readonly string _tempDir;

    public RepositoryGitOperationsThrowLoggingTests()
    {
        _previousLogger = Log.Logger;
        _sink = new CollectingSink();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(_sink)
            .CreateLogger();

        _tempDir = Path.Combine(Path.GetTempPath(), $"git-log-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        Log.Logger = _previousLogger;
        try { Directory.Delete(_tempDir, true); } catch { /* cleanup best-effort */ }
        GC.SuppressFinalize(this);
    }

    #region CheckoutRemoteBranch — remote branch not found

    [Fact]
    public void CheckoutRemoteBranch_BranchNotFound_LogsErrorBeforeThrowing()
    {
        // Initialize a bare repo so that "origin/nonexistent" won't exist
        LibGit2Sharp.Repository.Init(_tempDir);
        using (var repo = new LibGit2Sharp.Repository(_tempDir))
        {
            // Need at least one commit so repo is valid
            var sig = new LibGit2Sharp.Signature("Test", "test@test.com", DateTimeOffset.UtcNow);
            var filePath = Path.Combine(_tempDir, "init.txt");
            File.WriteAllText(filePath, "init");
            LibGit2Sharp.Commands.Stage(repo, "init.txt");
            repo.Commit("init", sig, sig, new LibGit2Sharp.CommitOptions());

            // Add a dummy origin remote (no actual remote branch)
            repo.Network.Remotes.Add("origin", "https://example.com/repo.git");
        }

        _sink.Clear();

        var act = () => RepositoryGitOperations.CheckoutRemoteBranch(_tempDir, "nonexistent-branch");

        act.Should().Throw<InvalidOperationException>();

        _sink.Events.Should().Contain(e =>
            e.Level == LogEventLevel.Error &&
            e.MessageTemplate.Text.Contains("Remote branch"));
    }

    #endregion

    #region CommitAll — no changes to commit

    [Fact]
    public void CommitAll_NoChanges_LogsWarningBeforeThrowing()
    {
        // Initialize repo with a commit (clean state)
        LibGit2Sharp.Repository.Init(_tempDir);
        using (var repo = new LibGit2Sharp.Repository(_tempDir))
        {
            var sig = new LibGit2Sharp.Signature("Test", "test@test.com", DateTimeOffset.UtcNow);
            var filePath = Path.Combine(_tempDir, "init.txt");
            File.WriteAllText(filePath, "init");
            LibGit2Sharp.Commands.Stage(repo, "init.txt");
            repo.Commit("init", sig, sig, new LibGit2Sharp.CommitOptions());
        }

        _sink.Clear();

        var act = () => RepositoryGitOperations.CommitAll(
            _tempDir, "test commit", blacklistedPaths: null, allowEmpty: false);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("No changes to commit");

        _sink.Events.Should().Contain(e =>
            e.Level == LogEventLevel.Warning &&
            e.MessageTemplate.Text.Contains("No changes to commit"));
    }

    #endregion

    #region EnsureForcePushLease — rewritten history

    [Fact]
    public void EnsureForcePushLease_RewrittenHistory_LogsTheRewriteNotAConflict()
    {
        LibGit2Sharp.Repository.Init(_tempDir);
        using var repo = new LibGit2Sharp.Repository(_tempDir);
        var sig = new LibGit2Sharp.Signature("Test", "test@test.com", DateTimeOffset.UtcNow);
        var options = new LibGit2Sharp.CommitOptions { AllowEmptyCommit = true };
        var olderSha = repo.Commit("older", sig, sig, options).Sha;
        var newer = repo.Commit("newer", sig, sig, options);
        repo.Refs.Add(RepositoryGitOperations.LeaseRefName("feature/x"), newer.Id, allowOverwrite: true);
        _sink.Clear();

        var act = () => RepositoryGitOperations.EnsureForcePushLease(repo, "feature/x", olderSha);

        act.Should().Throw<CodingAgent.Pipeline.Models.BranchPushRefusedException>();
        _sink.Events.Where(e => e.Level == LogEventLevel.Error).Should().ContainSingle()
            .Which.RenderMessage().Should().Contain("history was rewritten").And.NotContainEquivalentOf("conflict");
    }

    #endregion

    #region Helpers

    private sealed class CollectingSink : ILogEventSink
    {
        private readonly object _lock = new();
        private readonly List<LogEvent> _events = new();

        // Return a snapshot so callers enumerating Events are not affected by concurrent Emit calls.
        public IReadOnlyList<LogEvent> Events { get { lock (_lock) { return _events.ToList(); } } }

        public void Emit(LogEvent logEvent) { lock (_lock) { _events.Add(logEvent); } }

        public void Clear() { lock (_lock) { _events.Clear(); } }
    }

    #endregion
}
