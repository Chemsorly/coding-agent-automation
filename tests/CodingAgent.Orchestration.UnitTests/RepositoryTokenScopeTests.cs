using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Moq;
using Moq.Protected;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.UnitTests;

/// <summary>
/// What each run type's tokens may do: the policy in <see cref="RepositoryTokenScopes"/>, the permission set
/// <see cref="TokenVendingService"/> asks GitHub for per scope, and the scope of every config handed to a run.
/// </summary>
public class RepositoryTokenScopeTests
{
    // ── Policy: run type → scope ─────────────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.Implementation, null, RepositoryTokenScope.Push)]
    [InlineData(PipelineRunType.Review, null, RepositoryTokenScope.Review)]
    [InlineData(PipelineRunType.DecompositionAnalysis, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Decomposition, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Triage, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Consolidation, ConsolidationRunType.RefactoringDetection, RepositoryTokenScope.ReadAndIssues)]
    [InlineData(PipelineRunType.Consolidation, ConsolidationRunType.BrainConsolidation, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Consolidation, null, RepositoryTokenScope.Read)]
    public void ForRun_ShouldGiveWriteOnlyToARunThatPushes(
        PipelineRunType runType, ConsolidationRunType? consolidationType, RepositoryTokenScope expected)
    {
        RepositoryTokenScopes.ForRun(runType, consolidationType).Should().Be(expected);
    }

    /// <summary>A rework commits to the pull request's branch, so it needs what an implementation needs.</summary>
    [Fact]
    public void ForRun_ARework_ShouldPush()
    {
        RepositoryTokenScopes.ForRun(PipelineRunType.Rework, null).Should().Be(RepositoryTokenScope.Push);
    }

    [Fact]
    public void ForWorkItem_ARework_ShouldPush()
    {
        RepositoryTokenScopes.ForWorkItem(WorkItemTaskType.Rework, null).Should().Be(RepositoryTokenScope.Push);
    }

    /// <summary>An epic review only compares the epic with the code, so it must not get write access.</summary>
    [Fact]
    public void ForRun_AnEpicReview_ShouldReadOnly()
    {
        RepositoryTokenScopes.ForRun(PipelineRunType.EpicReview, null).Should().Be(RepositoryTokenScope.Read);
    }

    [Theory]
    [InlineData(PipelineRunType.Review)]
    [InlineData(PipelineRunType.DecompositionAnalysis)]
    [InlineData(PipelineRunType.Decomposition)]
    [InlineData(PipelineRunType.Triage)]
    public void ForRun_WhenTheRunIsNotAConsolidation_ShouldIgnoreAConsolidationKind(PipelineRunType runType)
    {
        RepositoryTokenScopes.ForRun(runType, ConsolidationRunType.RefactoringDetection)
            .Should().Be(RepositoryTokenScopes.ForRun(runType, null));
    }

    [Fact]
    public void ForRun_WhenTheRunTypeIsUnknown_ShouldReadOnly()
    {
        RepositoryTokenScopes.ForRun((PipelineRunType)999, null).Should().Be(RepositoryTokenScope.Read);
    }

    [Theory]
    [InlineData(WorkItemTaskType.Implementation, null, RepositoryTokenScope.Push)]
    [InlineData(WorkItemTaskType.Review, null, RepositoryTokenScope.Review)]
    [InlineData(WorkItemTaskType.Decomposition, null, RepositoryTokenScope.Read)]
    [InlineData(WorkItemTaskType.Triage, null, RepositoryTokenScope.Read)]
    [InlineData(WorkItemTaskType.Consolidation, ConsolidationRunType.RefactoringDetection, RepositoryTokenScope.ReadAndIssues)]
    [InlineData(WorkItemTaskType.Consolidation, ConsolidationRunType.BrainConsolidation, RepositoryTokenScope.Read)]
    [InlineData(WorkItemTaskType.Consolidation, null, RepositoryTokenScope.Read)]
    public void ForWorkItem_ShouldGiveWriteOnlyToAnImplementation(
        WorkItemTaskType taskType, ConsolidationRunType? consolidationType, RepositoryTokenScope expected)
    {
        RepositoryTokenScopes.ForWorkItem(taskType, consolidationType).Should().Be(expected);
    }

    [Fact]
    public void ForWorkItem_WhenTheTaskTypeIsUnknown_ShouldReadOnly()
    {
        RepositoryTokenScopes.ForWorkItem((WorkItemTaskType)999, null).Should().Be(RepositoryTokenScope.Read);
    }

    [Theory]
    [InlineData(RepositoryTokenScope.Push, RepositoryTokenScope.CiRead)]
    [InlineData(RepositoryTokenScope.Review, RepositoryTokenScope.Read)]
    [InlineData(RepositoryTokenScope.ReadAndIssues, RepositoryTokenScope.Read)]
    [InlineData(RepositoryTokenScope.Read, RepositoryTokenScope.Read)]
    public void ForPipeline_ShouldReadCiOnlyForARunThatPushes(RepositoryTokenScope runScope, RepositoryTokenScope expected)
    {
        RepositoryTokenScopes.ForPipeline(runScope).Should().Be(expected);
    }

    [Theory]
    [InlineData(RepositoryTokenScope.ReadAndIssues, RepositoryTokenScope.ReadAndIssues)]
    [InlineData(RepositoryTokenScope.Push, RepositoryTokenScope.Read)]
    [InlineData(RepositoryTokenScope.Review, RepositoryTokenScope.Read)]
    [InlineData(RepositoryTokenScope.Read, RepositoryTokenScope.Read)]
    public void ForIssueTracker_ShouldWriteIssuesOnlyWhenTheRepositoryTokenDoes(RepositoryTokenScope runScope, RepositoryTokenScope expected)
    {
        RepositoryTokenScopes.ForIssueTracker(runScope).Should().Be(expected);
    }

    // ── Vending: scope → permissions requested from GitHub ───────────────

    [Theory]
    [InlineData(RepositoryTokenScope.Read, "contents=read")]
    [InlineData(RepositoryTokenScope.Review, "contents=read pull_requests=write")]
    [InlineData(RepositoryTokenScope.ReadAndIssues, "contents=read issues=write")]
    [InlineData(RepositoryTokenScope.CiRead, "contents=read actions=read")]
    [InlineData(RepositoryTokenScope.Push, "contents=write pull_requests=write actions=read")]
    public async Task GenerateAgentTokenAsync_ShouldAskGitHubForExactlyTheScopesPermissions(
        RepositoryTokenScope scope, string expectedPermissions)
    {
        var expected = expectedPermissions.Split(' ')
            .Select(p => p.Split('='))
            .ToDictionary(p => p[0], p => p[1]);
        var (service, requests) = CreateCapturingService();

        await service.GenerateAgentTokenAsync(GitHubAppConfig("repo-1", "work-repo"), scope, CancellationToken.None);

        requests.Should().ContainSingle();
        requests[0].Permissions.Should().BeEquivalentTo(expected);
        requests[0].Repositories.Should().Equal("work-repo");
    }

    [Fact]
    public async Task GenerateAgentTokenAsync_WhenTheScopeIsUnknown_ShouldAskForReadOnly()
    {
        var (service, requests) = CreateCapturingService();

        await service.GenerateAgentTokenAsync(GitHubAppConfig("repo-1", "work-repo"), (RepositoryTokenScope)999, CancellationToken.None);

        requests[0].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read" });
    }

    [Fact]
    public async Task GenerateAgentTokenAsync_WithAnotherScope_ShouldNotServeTheCachedToken()
    {
        var (service, requests) = CreateCapturingService();
        var config = GitHubAppConfig("repo-1", "work-repo");

        await service.GenerateAgentTokenAsync(config, RepositoryTokenScope.Push, CancellationToken.None);
        await service.GenerateAgentTokenAsync(config, RepositoryTokenScope.Read, CancellationToken.None);
        await service.GenerateAgentTokenAsync(config, RepositoryTokenScope.Read, CancellationToken.None);

        requests.Select(r => r.Permissions["contents"]).Should().Equal("write", "read");
    }

    // ── Vending: the scope of every config a run is given ────────────────

    /// <summary>
    /// The configs a run gets: its repository, its brain, its CI config, an issue tracker (a refactoring scan) and
    /// an agent config without GitHub App credentials. Each names its own repository, so no token comes from the cache.
    /// </summary>
    private static ProviderConfig[] RunConfigs() =>
    [
        GitHubAppConfig("repo-1", "work-repo"),
        GitHubAppConfig("brain-1", "brain-repo", role: RepositoryRole.Brain),
        GitHubAppConfig("pipeline-1", "ci-repo", kind: ProviderKind.Pipeline),
        GitHubAppConfig("issue-1", "tracker-repo", kind: ProviderKind.Issue),
        new ProviderConfig { Id = "agent-1", Kind = ProviderKind.Agent, ProviderType = "KiroCli", DisplayName = "Agent", Settings = [] },
    ];

    [Theory]
    [InlineData(RepositoryTokenScope.Push, "write", "read", "read")]
    [InlineData(RepositoryTokenScope.Review, "read", "read", "read")]
    [InlineData(RepositoryTokenScope.ReadAndIssues, "read", "read", "read")]
    [InlineData(RepositoryTokenScope.Read, "read", "read", "read")]
    public async Task PrepareAgentConfigsAsync_ShouldScopeEachConfigByWhatTheRunDoesWithIt(
        RepositoryTokenScope repoScope, string repoContents, string pipelineContents, string issueContents)
    {
        var (service, requests) = CreateCapturingService();

        await service.PrepareAgentConfigsAsync(RunConfigs(), "repo-1", repoScope, CancellationToken.None);

        requests.Should().HaveCount(4, "the agent config has no GitHub App credentials");
        requests[0].Permissions["contents"].Should().Be(repoContents);
        requests[1].Permissions.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["contents"] = "write", ["pull_requests"] = "write", ["actions"] = "read" },
            "a writable brain keeps its write token");
        requests[2].Permissions["contents"].Should().Be(pipelineContents);
        requests[3].Permissions["contents"].Should().Be(issueContents);
    }

    [Fact]
    public async Task PrepareAgentConfigsAsync_ForAnImplementationRun_ShouldGiveItsCiConfigOnlyCiRead()
    {
        var (service, requests) = CreateCapturingService();

        await service.PrepareAgentConfigsAsync(RunConfigs(), "repo-1", RepositoryTokenScope.Push, CancellationToken.None);

        requests[2].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read", ["actions"] = "read" });
    }

    [Fact]
    public async Task PrepareAgentConfigsAsync_ForARefactoringScan_ShouldGiveIssueWriteToTheRepositoryAndTrackerOnly()
    {
        var (service, requests) = CreateCapturingService();

        await service.PrepareAgentConfigsAsync(RunConfigs(), "repo-1", RepositoryTokenScope.ReadAndIssues, CancellationToken.None);

        requests[0].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read", ["issues"] = "write" });
        requests[2].Permissions.Should().NotContainKey("issues");
        requests[3].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read", ["issues"] = "write" });
    }

    [Fact]
    public async Task PrepareAgentConfigsAsync_ForAReviewRun_ShouldLetOnlyTheRepositoryTokenWritePullRequests()
    {
        var (service, requests) = CreateCapturingService();

        await service.PrepareAgentConfigsAsync(RunConfigs(), "repo-1", RepositoryTokenScope.Review, CancellationToken.None);

        requests[0].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read", ["pull_requests"] = "write" });
        requests[2].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read" });
    }

    [Fact]
    public async Task PrepareAgentConfigsAsync_WithAReadOnlyBrain_ShouldGiveTheBrainAReadToken()
    {
        var (service, requests) = CreateCapturingService();

        await service.PrepareAgentConfigsAsync(
            RunConfigs(), "repo-1", RepositoryTokenScope.Push, CancellationToken.None,
            readOnlyConfigIds: new HashSet<string> { "brain-1" });

        requests[1].Permissions.Should().BeEquivalentTo(new Dictionary<string, string> { ["contents"] = "read" });
    }

    // ── ScopeForConfig: the rule for each config ─────────────────────────

    [Fact]
    public void ScopeForConfig_ABrainStoredWithoutItsRole_ShouldKeepItsWriteToken()
    {
        // A brain is the only repository config besides the run's own that a run is given.
        var brain = GitHubAppConfig("brain-1", "brain-repo");

        TokenVendingService.ScopeForConfig(brain, "repo-1", RepositoryTokenScope.Read, readOnlyConfigIds: null)
            .Should().Be(RepositoryTokenScope.Push);
    }

    [Fact]
    public void ScopeForConfig_ABrainThatIsAlsoTheRunsRepository_ShouldKeepItsWriteToken()
    {
        var brain = GitHubAppConfig("repo-1", "work-repo", role: RepositoryRole.Brain);

        TokenVendingService.ScopeForConfig(brain, "repo-1", RepositoryTokenScope.Read, readOnlyConfigIds: null)
            .Should().Be(RepositoryTokenScope.Push);
    }

    [Fact]
    public void ScopeForConfig_AReadOnlyConfig_ShouldReadEvenWhenTheRunPushes()
    {
        var repo = GitHubAppConfig("repo-1", "work-repo");

        TokenVendingService.ScopeForConfig(repo, "repo-1", RepositoryTokenScope.Push, new HashSet<string> { "repo-1" })
            .Should().Be(RepositoryTokenScope.Read);
    }

    [Theory]
    [InlineData(ProviderKind.Agent)]
    [InlineData(ProviderKind.Brain)]
    public void ScopeForConfig_AnyOtherKind_ShouldReadOnly(ProviderKind kind)
    {
        var config = GitHubAppConfig("other-1", "other-repo", kind: kind);

        TokenVendingService.ScopeForConfig(config, "repo-1", RepositoryTokenScope.Push, readOnlyConfigIds: null)
            .Should().Be(RepositoryTokenScope.Read);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static readonly string PrivateKeyBase64 = CreatePrivateKeyBase64();

    private static string CreatePrivateKeyBase64()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(rsa.ExportRSAPrivateKeyPem()));
    }

    private static ProviderConfig GitHubAppConfig(
        string id, string repo, ProviderKind kind = ProviderKind.Repository, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = id,
        Kind = kind,
        RepositoryRole = role,
        ProviderType = "GitHub",
        DisplayName = id,
        Settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.PrivateKeyBase64] = PrivateKeyBase64,
            [ProviderSettingKeys.ClientId] = "Iv1.abc",
            [ProviderSettingKeys.InstallationId] = "12345",
            [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
            [ProviderSettingKeys.Repo] = repo
        }
    };

    private sealed record TokenRequest(Dictionary<string, string> Permissions, List<string>? Repositories);

    /// <summary>A vending service whose GitHub calls are answered with a fresh token each and recorded in order.</summary>
    private static (TokenVendingService Service, List<TokenRequest> Requests) CreateCapturingService()
    {
        var requests = new List<TokenRequest>();
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>(async (req, ct) =>
            {
                using var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                var permissions = body.RootElement.GetProperty("permissions").EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.GetString()!);
                var repositories = body.RootElement.TryGetProperty("repositories", out var repos)
                    ? repos.EnumerateArray().Select(r => r.GetString()!).ToList()
                    : null;
                requests.Add(new TokenRequest(permissions, repositories));
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { token = $"ghs_{requests.Count}", expires_at = "2099-12-01T00:00:00Z" }),
                        System.Text.Encoding.UTF8, "application/json")
                };
            });

        return (new TokenVendingService(new Mock<ILogger>().Object, new HttpClient(handler.Object)), requests);
    }
}
