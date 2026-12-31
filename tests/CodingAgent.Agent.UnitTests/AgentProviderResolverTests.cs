using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="AgentProviderResolver"/>.
/// Verifies that partial provider creation failures trigger disposal of already-created providers.
/// </summary>
public class AgentProviderResolverTests
{
    private readonly Mock<Serilog.ILogger> _mockLogger = new();

    // ── ResolveAsync — Provider Creation Failure Disposes Earlier Providers ──
    // TODO: Add a test where one DisposeAsync call throws during cleanup and verify remaining providers
    // are still disposed (resilient cleanup via ProviderDisposer).

    [Fact]
    public async Task ResolveAsync_AgentProviderCreationFails_DisposesRepoProviderAndThrows()
    {
        // Arrange — mock factory where CreateRepositoryProvider succeeds but CreateAgentProvider throws.
        var resolver = new AgentProviderResolver(_mockLogger.Object);

        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var mockFactory = new Mock<IProviderFactory>();
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockRepoProvider.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()))
            .Throws(new NotSupportedException("Unsupported agent type"));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "UnsupportedAgentType",
            DisplayName = "Bad Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-agent-creation-fail",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        // Act — CreateAgentProvider throws after repoProvider is already created
        var act = () => resolver.ResolveAsync(job, mockFactory.Object, mockFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        // Assert — NotSupportedException propagates and repoProvider.DisposeAsync was called
        await act.Should().ThrowAsync<NotSupportedException>();
        mockRepoProvider.Verify(p => p.DisposeAsync(), Times.Once());
    }

    [Fact]
    public async Task ResolveAsync_PipelineProviderCreationFails_DisposesEarlierProvidersAndThrows()
    {
        // Arrange — mock factory where repo+agent creation succeeds but pipeline provider creation throws.
        var resolver = new AgentProviderResolver(_mockLogger.Object);

        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var mockFactory = new Mock<IProviderFactory>();
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockRepoProvider.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockAgentProvider.Object);
        mockFactory.Setup(f => f.CreatePipelineProviderAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("Unsupported pipeline type"));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };
        var pipelineConfig = new ProviderConfig
        {
            Id = "pipeline-1",
            Kind = ProviderKind.Pipeline,
            ProviderType = "UnsupportedPipelineType",
            DisplayName = "Bad Pipeline",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-pipeline-creation-fail",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineProviderConfigId = "pipeline-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig, pipelineConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        // Act — CreatePipelineProviderAsync throws after repo+agent providers are created
        var act = () => resolver.ResolveAsync(job, mockFactory.Object, mockFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        // Assert — NotSupportedException propagates and both earlier providers are disposed
        await act.Should().ThrowAsync<NotSupportedException>();
        mockRepoProvider.Verify(p => p.DisposeAsync(), Times.Once());
        mockAgentProvider.Verify(p => p.DisposeAsync(), Times.Once());
    }

    // ── ResolveAsync — Failing Validation Disposes Every Created Provider ──

    [Fact]
    public async Task ResolveAsync_RepositoryValidationFails_DisposesAllProvidersAndThrows()
    {
        var providers = new AllProviders();
        var failure = new HttpRequestException("Repository validation failed");
        providers.Repository.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        await AssertThrowsAndDisposesAllAsync(providers, failure);
    }

    [Fact]
    public async Task ResolveAsync_AgentValidationFails_DisposesAllProvidersAndThrows()
    {
        var providers = new AllProviders();
        var failure = new HttpRequestException("Agent validation failed");
        providers.Agent.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        await AssertThrowsAndDisposesAllAsync(providers, failure);
    }

    [Fact]
    public async Task ResolveAsync_PipelineValidationFails_DisposesAllProvidersAndThrows()
    {
        var providers = new AllProviders();
        var failure = new HttpRequestException("CI validation failed");
        providers.Pipeline.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        await AssertThrowsAndDisposesAllAsync(providers, failure);
    }

    /// <summary>Resolves a job that uses all four providers and checks that the failure leaves none behind.</summary>
    private async Task AssertThrowsAndDisposesAllAsync(AllProviders providers, Exception failure)
    {
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var repoConfig = Config("repo-1", ProviderKind.Repository);
        var brainConfig = Config("brain-1", ProviderKind.Repository);
        var agentConfig = Config("agent-1", ProviderKind.Agent);
        var pipelineConfig = Config("pipeline-1", ProviderKind.Pipeline);

        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(providers.Repository.Object);
        factory.Setup(f => f.CreateRepositoryProvider(brainConfig)).Returns(providers.Brain.Object);
        factory.Setup(f => f.CreateAgentProvider(agentConfig)).Returns(providers.Agent.Object);
        factory.Setup(f => f.CreatePipelineProviderAsync(pipelineConfig, It.IsAny<CancellationToken>()))
            .ReturnsAsync(providers.Pipeline.Object);

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-validation-fail",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "brain-1",
            PipelineProviderConfigId = "pipeline-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, brainConfig, agentConfig, pipelineConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var act = () => resolver.ResolveAsync(job, factory.Object, factory.Object, repoConfig, agentConfig, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(failure);
        providers.Repository.Verify(p => p.DisposeAsync(), Times.Once());
        providers.Agent.Verify(p => p.DisposeAsync(), Times.Once());
        providers.Brain.Verify(p => p.DisposeAsync(), Times.Once());
        providers.Pipeline.Verify(p => p.DisposeAsync(), Times.Once());
    }

    private static ProviderConfig Config(string id, ProviderKind kind) => new()
    {
        Id = id,
        Kind = kind,
        ProviderType = "GitHub",
        DisplayName = id,
        Settings = new Dictionary<string, string>()
    };

    private sealed class AllProviders
    {
        public Mock<IRepositoryProvider> Repository { get; } = new();
        public Mock<IAgentProvider> Agent { get; } = new();
        public Mock<IRepositoryProvider> Brain { get; } = new();
        public Mock<IPipelineProvider> Pipeline { get; } = new();
    }

    // TODO: Add a test where additionalRepoProviders have been created (via ProjectContext with
    // DecompositionAnalysis run type) and a subsequent ValidateAsync call fails, verifying that
    // all additional repo providers are also disposed in the catch block.

    // ── ResolveAdditionalRepoProviders — project repositories use their own vended token ──

    [Fact]
    public async Task ResolveAsync_ProjectEpic_CreatesTheOtherProjectReposWithTheProjectRepoFactory()
    {
        // The orchestrator proxy's token refresh only covers the job's primary repository, so the
        // other project repositories must be created by the factory that uses their config's token.
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var primaryRepoProvider = new Mock<IRepositoryProvider>();
        primaryRepoProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var agentProvider = new Mock<IAgentProvider>();
        agentProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var webRepoProvider = new Mock<IRepositoryProvider>();

        var repoConfig = new ProviderConfig
        {
            Id = "repo-api",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "api",
            Settings = new Dictionary<string, string>()
        };
        var webConfig = new ProviderConfig
        {
            Id = "repo-web",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "web",
            Settings = new Dictionary<string, string> { ["token"] = "vended-for-web" }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var jobFactory = new Mock<IProviderFactory>();
        jobFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(primaryRepoProvider.Object);
        jobFactory.Setup(f => f.CreateAgentProvider(agentConfig)).Returns(agentProvider.Object);
        var projectRepoFactory = new Mock<IProviderFactory>();
        projectRepoFactory.Setup(f => f.CreateRepositoryProvider(webConfig)).Returns(webRepoProvider.Object);

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-project-epic",
            IssueIdentifier = "7",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "7", Title = "Epic", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RunType = PipelineRunType.DecompositionAnalysis,
            RepoProviderConfigId = "repo-api",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, webConfig, agentConfig],
            ProjectContext = new DecompositionProjectContext
            {
                ProjectName = "Shop",
                Repositories =
                [
                    new RepositoryTarget { TemplateName = "api", Description = "", RepoProviderId = "repo-api" },
                    new RepositoryTarget { TemplateName = "web", Description = "", RepoProviderId = "repo-web" }
                ]
            },
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var result = await resolver.ResolveAsync(
            job, jobFactory.Object, projectRepoFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        result.AdditionalRepoProviders.Should().ContainSingle()
            .Which.TemplateName.Should().Be("web");
        projectRepoFactory.Verify(f => f.CreateRepositoryProvider(webConfig), Times.Once);
        jobFactory.Verify(f => f.CreateRepositoryProvider(webConfig), Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_EpicReviewOfAProjectEpic_CreatesTheOtherProjectRepos()
    {
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var apiConfig = new ProviderConfig { Id = "repo-api", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "api" };
        var webConfig = new ProviderConfig { Id = "repo-web", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "web" };
        var agentConfig = new ProviderConfig { Id = "agent-1", Kind = ProviderKind.Agent, ProviderType = "KiroCli", DisplayName = "Agent" };
        var jobFactory = new Mock<IProviderFactory>();
        jobFactory.Setup(f => f.CreateRepositoryProvider(apiConfig)).Returns(Mock.Of<IRepositoryProvider>());
        jobFactory.Setup(f => f.CreateAgentProvider(agentConfig)).Returns(Mock.Of<IAgentProvider>());
        var projectRepoFactory = new Mock<IProviderFactory>();
        projectRepoFactory.Setup(f => f.CreateRepositoryProvider(webConfig)).Returns(Mock.Of<IRepositoryProvider>());

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-epic-review",
            IssueIdentifier = "7",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "7", Title = "Epic", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RunType = PipelineRunType.EpicReview,
            RepoProviderConfigId = "repo-api",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [apiConfig, webConfig, agentConfig],
            ProjectContext = new DecompositionProjectContext
            {
                ProjectName = "Shop",
                Repositories = [new RepositoryTarget { TemplateName = "web", Description = "", RepoProviderId = "repo-web" }]
            },
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var result = await resolver.ResolveAsync(
            job, jobFactory.Object, projectRepoFactory.Object, apiConfig, agentConfig, CancellationToken.None);

        result.AdditionalRepoProviders.Should().ContainSingle().Which.TemplateName.Should().Be("web");
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation, true, true)]
    [InlineData(PipelineRunType.Review, true, true)]
    [InlineData(PipelineRunType.Implementation, false, false)]
    public async Task ResolveAsync_ProjectReview_CreatesTheOtherProjectReposOnlyWithProjectReviewers(
        PipelineRunType runType, bool withProjectReviewers, bool expectClone)
    {
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var primaryRepoProvider = new Mock<IRepositoryProvider>();
        var agentProvider = new Mock<IAgentProvider>();
        var webRepoProvider = new Mock<IRepositoryProvider>();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-api",
            Kind = ProviderKind.Repository,
            ProviderType = "GitLab",
            DisplayName = "api",
            Settings = new Dictionary<string, string>()
        };
        var webConfig = new ProviderConfig
        {
            Id = "repo-web",
            Kind = ProviderKind.Repository,
            ProviderType = "GitLab",
            DisplayName = "web",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        var jobFactory = new Mock<IProviderFactory>();
        jobFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(primaryRepoProvider.Object);
        jobFactory.Setup(f => f.CreateAgentProvider(agentConfig)).Returns(agentProvider.Object);
        var projectRepoFactory = new Mock<IProviderFactory>();
        projectRepoFactory.Setup(f => f.CreateRepositoryProvider(webConfig)).Returns(webRepoProvider.Object);

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-project-review",
            IssueIdentifier = "12",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "12", Title = "Add the order endpoint", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RunType = runType,
            RepoProviderConfigId = "repo-api",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, webConfig, agentConfig],
            ProjectReviewers = withProjectReviewers ? [new ReviewAgent { Name = "ProjectReviewer", Prompt = "Check it." }] : [],
            // The run's own repository is the workspace, and a repository without a config in the assignment cannot be
            // cloned: neither gets a provider
            ProjectReviewRepositories =
            [
                new RepositoryTarget { TemplateName = "api", Description = "", RepoProviderId = "repo-api" },
                new RepositoryTarget { TemplateName = "web", Description = "", RepoProviderId = "repo-web" },
                new RepositoryTarget { TemplateName = "docs", Description = "", RepoProviderId = "repo-docs" }
            ],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var result = await resolver.ResolveAsync(
            job, jobFactory.Object, projectRepoFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        if (expectClone)
            result.AdditionalRepoProviders.Should().ContainSingle().Which.TemplateName.Should().Be("web");
        else
            result.AdditionalRepoProviders.Should().BeNull();
    }

    // ── ResolveBrainProviderAsync null/skip paths ─────────────────────────

    [Fact]
    public async Task ResolveAsync_EmptyBrainProviderConfigId_ReturnsBrainProviderNull()
    {
        // When the job has no BrainProviderConfigId, brain provider resolution is skipped entirely.
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockRepoProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockAgentProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockFactory = new Mock<IProviderFactory>();
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockRepoProvider.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockAgentProvider.Object);

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-no-brain",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "",          // explicitly empty — no brain
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var result = await resolver.ResolveAsync(job, mockFactory.Object, mockFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        result.BrainProvider.Should().BeNull();
        // Verify factory was never asked to create a brain provider
        mockFactory.Verify(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == "brain-1")), Times.Never);
    }

    [Fact]
    public async Task ResolveAsync_BrainProviderConfigNotInProvidersBag_ReturnsBrainProviderNull()
    {
        // When the job has a BrainProviderConfigId but the config is not in the bag, brain is null.
        var resolver = new AgentProviderResolver(_mockLogger.Object);
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockRepoProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockAgentProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockFactory = new Mock<IProviderFactory>();
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockRepoProvider.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockAgentProvider.Object);

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-brain-missing",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "brain-missing",   // ID present but config not in the bag
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],  // brain config intentionally absent
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        var result = await resolver.ResolveAsync(job, mockFactory.Object, mockFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        result.BrainProvider.Should().BeNull();
    }

    [Fact]
    public async Task ResolveAsync_BrainProviderValidationFails_ReturnsBrainProviderNullAndLogs()
    {
        // When ValidateAsync throws on the brain provider, the error is caught,
        // the provider is disposed, and null is returned (brain sync disabled for this run).
        var resolver = new AgentProviderResolver(_mockLogger.Object);

        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockRepoProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockAgentProvider.Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var mockBrainProvider = new Mock<IRepositoryProvider>();
        mockBrainProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockBrainProvider
            .Setup(p => p.ValidateAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("brain repo not found"));

        var mockFactory = new Mock<IProviderFactory>();
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain",
            Settings = new Dictionary<string, string>()
        };
        // Distinguish brain from repo provider by ProviderConfig identity
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == "repo-1")))
            .Returns(mockRepoProvider.Object);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == "brain-1")))
            .Returns(mockBrainProvider.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockAgentProvider.Object);

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-brain-validate-fail",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "brain-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig, brainConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        // Should NOT throw — validation failure for brain is gracefully handled
        var result = await resolver.ResolveAsync(job, mockFactory.Object, mockFactory.Object, repoConfig, agentConfig, CancellationToken.None);

        result.BrainProvider.Should().BeNull();
        // Brain provider was created and then disposed after validation failure
        // TODO [WARNING]: Times.Once() is correct for this scenario (only the ResolveBrainProviderAsync catch
        // path fires). However, if a future refactor merges cleanup paths or adds a second disposal route
        // (e.g., via DisposeAllAsync on the outer catch), DisposeAsync could be called twice, causing this
        // assertion to fail with a misleading "expected 1, was 2" message. Consider AtLeastOnce() if the
        // exact disposal count stops being meaningful, or add a comment when the second disposal path lands.
        mockBrainProvider.Verify(p => p.DisposeAsync(), Times.Once());
        // A warning should have been logged about the validation failure
        // TODO [WARNING]: This Verify targets Warning<T0,T1>(Exception, string, T0, T1) with two string
        // type params — correct only if the production call passes exactly two string-typed template
        // arguments after the message template. If AgentProviderResolver.ResolveBrainProviderAsync
        // is changed to pass a non-string arg or a third arg, the overload resolution changes and this
        // Verify silently matches a different (or no) overload. Verify against the actual production
        // call signature if the log template changes.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(s => s.Contains("Brain provider validation failed")),
            It.IsAny<string>(), It.IsAny<string>()),
            Times.Once);
    }
}
