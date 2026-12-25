using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// The scope of a refreshed GitHub App token per run type: <see cref="AgentTokenRefreshService"/> takes it from the
/// run's stored work item (or the in-memory run the API built from it), never from the agent's request.
/// </summary>
public sealed class AgentTokenRefreshServiceScopeTests
{
    private const string Job = "job-1";

    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<ITokenVendingService> _tokenVending = new();
    private readonly ProviderConfig _repoConfig = GitHubAppConfig("repo-1");

    public AgentTokenRefreshServiceScopeTests()
    {
        _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_repoConfig);
        _tokenVending.Setup(t => t.GenerateAgentTokenAsync(It.IsAny<ProviderConfig>(), It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("ghs_token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    private AgentTokenRefreshService CreateService() => new(_facade.Object, _tokenVending.Object, new Mock<ILogger>().Object);

    private void SetupRun(PipelineRunType runType, ConsolidationRunType? consolidationType = null, string? brainId = null) =>
        _facade.Setup(f => f.GetRun(Job)).Returns(new PipelineRun
        {
            RunId = Job,
            IssueIdentifier = "org/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "issue-1",
            RepoProviderConfigId = "repo-1",
            BrainProviderConfigId = brainId,
            RunType = runType,
            ConsolidationType = consolidationType
        });

    private void SetupWorkItemOnly(WorkItemTaskType taskType, ConsolidationRunType? consolidationType = null)
    {
        _facade.Setup(f => f.GetRun(Job)).Returns((PipelineRun?)null);
        _facade.Setup(f => f.GetWorkItemProviderConfigIdsAsync(Job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("repo-1", (string?)null));
        SetupRecord(taskType, consolidationType);
    }

    private void SetupRecord(WorkItemTaskType taskType, ConsolidationRunType? consolidationType) =>
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.Is<JobId>(j => j.Value == Job), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemRunRecord
            {
                TaskType = taskType,
                IssueIdentifier = "org/repo#1",
                IssueProviderConfigId = "issue-1",
                RepoProviderConfigId = "repo-1",
                ConsolidationRunType = consolidationType
            });

    private void VerifyScope(RepositoryTokenScope expected)
    {
        _tokenVending.Verify(t => t.GenerateAgentTokenAsync(_repoConfig, expected, It.IsAny<CancellationToken>()), Times.Once);
        _tokenVending.Verify(
            t => t.GenerateAgentTokenAsync(It.IsAny<ProviderConfig>(), It.Is<RepositoryTokenScope>(s => s != expected), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Repository token, in-memory run ──────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.Implementation, null, RepositoryTokenScope.Push)]
    [InlineData(PipelineRunType.Review, null, RepositoryTokenScope.Review)]
    [InlineData(PipelineRunType.DecompositionAnalysis, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Decomposition, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Triage, null, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Consolidation, ConsolidationRunType.RefactoringDetection, RepositoryTokenScope.ReadAndIssues)]
    public async Task RefreshTokenAsync_RepositoryToken_ShouldHaveTheRunTypesScope(
        PipelineRunType runType, ConsolidationRunType? consolidationType, RepositoryTokenScope expected)
    {
        SetupRun(runType, consolidationType);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None);

        VerifyScope(expected);
    }

    [Theory]
    [InlineData(PipelineRunType.Review, true)]
    [InlineData(PipelineRunType.Triage, true)]
    [InlineData(PipelineRunType.Implementation, true)]
    [InlineData(PipelineRunType.Review, false)]
    public async Task RefreshTokenAsync_WhatTheAgentAsksFor_ShouldNotChangeTheScope(PipelineRunType runType, bool includeIssuePermission)
    {
        SetupRun(runType);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None, includeIssuePermission);

        VerifyScope(RepositoryTokenScopes.ForRun(runType, null));
    }

    // ── Repository token, stored work item ───────────────────────────────

    [Theory]
    [InlineData(WorkItemTaskType.Implementation, null, RepositoryTokenScope.Push)]
    [InlineData(WorkItemTaskType.Review, null, RepositoryTokenScope.Review)]
    [InlineData(WorkItemTaskType.Decomposition, null, RepositoryTokenScope.Read)]
    [InlineData(WorkItemTaskType.Triage, null, RepositoryTokenScope.Read)]
    [InlineData(WorkItemTaskType.Consolidation, ConsolidationRunType.RefactoringDetection, RepositoryTokenScope.ReadAndIssues)]
    public async Task RefreshTokenAsync_WithoutAnInMemoryRun_ShouldTakeTheScopeFromTheStoredWorkItem(
        WorkItemTaskType taskType, ConsolidationRunType? consolidationType, RepositoryTokenScope expected)
    {
        SetupWorkItemOnly(taskType, consolidationType);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None);

        VerifyScope(expected);
    }

    [Fact]
    public async Task RefreshTokenAsync_ForAConsolidationRunRebuiltWithoutItsKind_ShouldTakeTheKindFromTheStoredWorkItem()
    {
        // A refactoring scan restored after an API restart may not carry its kind in memory.
        SetupRun(PipelineRunType.Consolidation, consolidationType: null);
        SetupRecord(WorkItemTaskType.Consolidation, ConsolidationRunType.RefactoringDetection);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None);

        VerifyScope(RepositoryTokenScope.ReadAndIssues);
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenNeitherARunNorAWorkItemRecordIsFound_ShouldVendAReadToken()
    {
        _facade.Setup(f => f.GetRun(Job)).Returns((PipelineRun?)null);
        _facade.Setup(f => f.GetWorkItemProviderConfigIdsAsync(Job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("repo-1", (string?)null));
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemRunRecord?)null);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None);

        VerifyScope(RepositoryTokenScope.Read);
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenTheWorkItemRecordCannotBeRead_ShouldVendNoToken()
    {
        _facade.Setup(f => f.GetRun(Job)).Returns((PipelineRun?)null);
        _facade.Setup(f => f.GetWorkItemProviderConfigIdsAsync(Job, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("repo-1", (string?)null));
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection refused"));

        var act = () => CreateService().RefreshTokenAsync(Job, ProviderKind.Repository, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _tokenVending.Verify(
            t => t.GenerateAgentTokenAsync(It.IsAny<ProviderConfig>(), It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── A brain review gets a token for its brain only ───────────────────

    public static TheoryData<string, ProviderKind, bool> ReviewRequests()
    {
        var data = new TheoryData<string, ProviderKind, bool>();
        foreach (var source in new[] { "run", "rebuilt run", "work item" })
        {
            foreach (var kind in new[] { ProviderKind.Repository, ProviderKind.Pipeline, ProviderKind.Issue })
            {
                data.Add(source, kind, false);
                data.Add(source, kind, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ReviewRequests))]
    public async Task RefreshTokenAsync_ForABrainReview_ShouldVendNoTokenButItsBrains(string source, ProviderKind kind, bool isGitLab)
    {
        SetupReview(source);
        if (isGitLab)
        {
            // A GitLab token cannot be narrowed: it would go out as it is stored.
            _facade.Setup(f => f.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>())).ReturnsAsync(
                new ProviderConfig
                {
                    Id = "repo-1",
                    Kind = ProviderKind.Repository,
                    ProviderType = "GitLab",
                    DisplayName = "repo-1",
                    Settings = new Dictionary<string, string> { [ProviderSettingKeys.AccessToken] = "glpat-repo" }
                });
        }

        var act = () => CreateService().RefreshTokenAsync(Job, kind, CancellationToken.None);

        (await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>()).WithMessage("*brain review*");
        _tokenVending.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("run")]
    [InlineData("rebuilt run")]
    [InlineData("work item")]
    public async Task RefreshTokenAsync_ForABrainReview_ShouldVendTheBrainsToken(string source)
    {
        SetupReview(source);
        var brain = GitHubAppConfig("brain-1");
        _facade.Setup(f => f.GetProviderConfigByIdAsync("brain-1", ProviderKind.Repository, It.IsAny<CancellationToken>())).ReturnsAsync(brain);

        (await CreateService().RefreshTokenAsync(Job, ProviderKind.Brain, CancellationToken.None)).Token.Should().Be("ghs_token");

        _tokenVending.Verify(t => t.GenerateAgentTokenAsync(brain, RepositoryTokenScope.Push, It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupReview(string source)
    {
        if (source == "work item")
            SetupWorkItemOnly(WorkItemTaskType.Consolidation, ConsolidationRunType.BrainConsolidation);
        else
            SetupRun(PipelineRunType.Consolidation, source == "run" ? ConsolidationRunType.BrainConsolidation : null, "brain-1");
        if (source == "rebuilt run")
            SetupRecord(WorkItemTaskType.Consolidation, ConsolidationRunType.BrainConsolidation);
        _facade.Setup(f => f.GetWorkItemProviderConfigIdsAsync(Job, It.IsAny<CancellationToken>())).ReturnsAsync(("repo-1", "brain-1"));
    }

    // ── CI token and other kinds ─────────────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.Implementation, RepositoryTokenScope.CiRead)]
    [InlineData(PipelineRunType.Review, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Decomposition, RepositoryTokenScope.Read)]
    [InlineData(PipelineRunType.Triage, RepositoryTokenScope.Read)]
    public async Task RefreshTokenAsync_PipelineToken_ShouldOnlyReadCiForARunThatPushes(
        PipelineRunType runType, RepositoryTokenScope expected)
    {
        SetupRun(runType);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Pipeline, CancellationToken.None);

        VerifyScope(expected);
    }

    [Theory]
    [InlineData(ProviderKind.Issue)]
    [InlineData(ProviderKind.Agent)]
    public async Task RefreshTokenAsync_AnyOtherKind_ShouldVendAReadTokenEvenForAnImplementationRun(ProviderKind kind)
    {
        SetupRun(PipelineRunType.Implementation);

        await CreateService().RefreshTokenAsync(Job, kind, CancellationToken.None);

        VerifyScope(RepositoryTokenScope.Read);
    }

    // ── A refactoring scan's token for its issue tracker ─────────────────

    /// <summary>A refactoring scan of <paramref name="templateId"/>, in a project with two templates.</summary>
    private void SetupScan(string templateId)
    {
        var projectId = Guid.NewGuid();
        SetupRun(PipelineRunType.Consolidation, ConsolidationRunType.RefactoringDetection);
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.Is<JobId>(j => j.Value == Job), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemRunRecord
            {
                TaskType = WorkItemTaskType.Consolidation,
                IssueIdentifier = "org/repo#1",
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                ProjectId = projectId,
                ConsolidationRunType = ConsolidationRunType.RefactoringDetection,
                ConsolidationTemplateId = templateId
            });
        _facade.Setup(f => f.LoadTemplatesForProjectAsync(
                It.Is<ProjectId>(p => p.Value == projectId.ToString("D")), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Template("template-0", "tracker-0"), Template("template-1", "tracker-1")]);
    }

    private ProviderConfig SetupTracker(string trackerId)
    {
        var tracker = GitHubAppConfig(trackerId);
        _facade.Setup(f => f.GetProviderConfigByIdAsync(trackerId, ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tracker);
        return tracker;
    }

    private static PipelineJobTemplate Template(string id, string issueProviderId) =>
        new() { Id = id, Name = id, IssueProviderId = issueProviderId, RepoProviderId = "repo-1" };

    [Fact]
    public async Task RefreshTokenAsync_IssueTokenOfARefactoringScan_ShouldBeForItsTemplatesTracker()
    {
        SetupScan("template-1");
        var tracker = SetupTracker("tracker-1");

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Issue, CancellationToken.None);

        _tokenVending.Verify(
            t => t.GenerateAgentTokenAsync(tracker, RepositoryTokenScope.ReadAndIssues, It.IsAny<CancellationToken>()), Times.Once);
        _tokenVending.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("template-1", new[] { "tracker-0" }, 1)] // the tracker's config is gone
    [InlineData("template-9", new[] { "tracker-0", "tracker-1" }, 0)] // the template is gone
    public async Task RefreshTokenAsync_WhenTheTrackerOfARefactoringScanIsNotFound_ShouldVendNoToken(
        string templateId, string[] existingTrackers, int trackerLookups)
    {
        SetupScan(templateId);
        foreach (var trackerId in existingTrackers)
            SetupTracker(trackerId);

        var act = () => CreateService().RefreshTokenAsync(Job, ProviderKind.Issue, CancellationToken.None);

        (await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>()).WithMessage("*issue tracker*");
        _facade.Verify(
            f => f.GetProviderConfigByIdAsync(It.IsAny<string>(), ProviderKind.Issue, It.IsAny<CancellationToken>()),
            Times.Exactly(trackerLookups));
        _tokenVending.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RefreshTokenAsync_WhenARefactoringScanHasNoProject_ShouldVendNoToken()
    {
        // Deleting a project empties the project of its work items.
        SetupRun(PipelineRunType.Consolidation, ConsolidationRunType.RefactoringDetection);
        SetupRecord(WorkItemTaskType.Consolidation, ConsolidationRunType.RefactoringDetection);

        var act = () => CreateService().RefreshTokenAsync(Job, ProviderKind.Issue, CancellationToken.None);

        (await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>()).WithMessage("*issue tracker*");
        _tokenVending.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RefreshTokenAsync_IssueTokenOfAnImplementationRunWithAStoredWorkItem_ShouldBeAReadTokenForItsRepository()
    {
        SetupRun(PipelineRunType.Implementation);
        SetupRecord(WorkItemTaskType.Implementation, consolidationType: null);

        await CreateService().RefreshTokenAsync(Job, ProviderKind.Issue, CancellationToken.None);

        VerifyScope(RepositoryTokenScope.Read);
    }

    private static ProviderConfig GitHubAppConfig(string id) => new()
    {
        Id = id,
        Kind = ProviderKind.Repository,
        ProviderType = "GitHub",
        DisplayName = id,
        Settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.PrivateKeyBase64] = "dGVzdA==",
            [ProviderSettingKeys.ClientId] = "client-1",
            [ProviderSettingKeys.InstallationId] = "12345"
        }
    };
}
