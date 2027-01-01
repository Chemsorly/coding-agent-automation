using AwesomeAssertions;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using ILogger = Serilog.ILogger;
// ReSharper disable InconsistentNaming

namespace CodingAgent.Web.UnitTests;

/// <summary>
/// Unit tests for <see cref="DispatchOrchestrationService"/>.
/// Verifies label swap, run creation, and provider config prep.
/// </summary>
public partial class DispatchOrchestrationServiceTests
{
    private readonly Mock<IConfigurationStore> _mockProviderConfigStore = new();
    private readonly Mock<IProviderFactory> _mockProviderFactory = new();
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<ITokenVendingService> _mockTokenVending = new();
    private readonly Mock<IWorkDistributor> _mockWorkDistributor = new();
    private readonly Mock<ILogger> _mockLogger = new();
    private readonly OrchestratorRunService _runService;
    private readonly DispatchResolutionService _resolution;

    private static readonly PipelineConfiguration TestConfig = new()
    {
        WorkspaceBaseDirectory = "/tmp/workspace"
    };

    private static readonly PipelineProject TestProject = new()
    {
        Id = "11110000-0000-0000-0000-000000000001",
        Name = "TestProject",
        Enabled = true
    };

    private static readonly ProviderConfig TestRepoConfig = new()
    {
        Id = "repo-1",
        DisplayName = "Repo",
        ProviderType = "github",
        Kind = ProviderKind.Repository
    };

    public DispatchOrchestrationServiceTests()
    {
        _runService = new OrchestratorRunService(_mockLogger.Object);
        _resolution = new DispatchResolutionService(
            new QualityGateResolver(),
            new ReviewerResolver(),
            _mockProviderConfigStore.Object);
    }

    private DispatchOrchestrationService CreateService()
    {
        // Setup provider factory to return dummy providers (needed by DispatchRunCreationService)
        var mockRepoProvider = new Mock<IRepositoryProvider>();
        mockRepoProvider.Setup(p => p.RepositoryFullName).Returns("owner/repo");
        _mockProviderFactory
            .Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockRepoProvider.Object);

        return new DispatchOrchestrationService(
            new DispatchOrchestrationServiceDependencies(
                new DispatchInfrastructure(
                    _mockTokenVending.Object,
                    _mockProviderFactory.Object,
                    _mockLabelService.Object,
                    _resolution),
                _mockWorkDistributor.Object,
                _mockProviderConfigStore.Object),
            _mockLogger.Object);
    }

    private void SetupStandardMocks()
    {
        _mockProviderConfigStore
            .Setup(s => s.LoadQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());

        _mockProviderConfigStore
            .Setup(s => s.LoadReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReviewerConfiguration>());

        // LoadPipelineConfigAsync: PipelineConfigurationResolver.ResolveAsync inside PrepareDispatchCoreAsync.
        _mockProviderConfigStore
            .Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestConfig);

        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestRepoConfig);

        _mockProviderConfigStore
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { TestRepoConfig });

        _mockProviderConfigStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());

        // Issue provider mock
        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "issue-42",
                Title = "Test Issue Title",
                Description = "## Requirements\nDo the thing",
                Labels = ["agent:next"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());

        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        // Token vending pass-through
        _mockTokenVending
            .Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(),
                It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlySet<string>?>()))
            .Returns<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => Task.FromResult(configs));
    }

    [Fact]
    public async Task PrepareAsync_WithValidInputs_ReturnsResult()
    {
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.IssueDetail.Title.Should().Be("Test Issue Title");
        result.CreatedRun.Should().NotBeNull();
        result.CreatedRun.IssueIdentifier.Value.Should().Be("issue-42");
        result.Project.Id.Should().Be("11110000-0000-0000-0000-000000000001");
        result.PipelineConfiguration.Should().NotBeNull();
    }

    [Fact]
    public async Task PrepareAsync_DoesNotSwapLabel()
    {
        SetupStandardMocks();
        var service = CreateService();

        await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        // Label swap is deferred to ConfirmDistributionLabelAsync (#997)
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), AgentLabels.InProgress,
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConfirmDistributionLabelAsync_SwapsLabelToInProgress()
    {
        SetupStandardMocks();
        var service = CreateService();

        var request = new JobDistributionRequest
        {
            IssueIdentifier = "issue-42",
            IssueProviderConfigId = "issue-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 3600
        };

        await service.ConfirmDistributionLabelAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync("issue-1", "issue-42", AgentLabels.InProgress,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ConfirmDistributionLabelAsync_Review_LabelsThePullRequestInTheRepository()
    {
        SetupStandardMocks();
        var service = CreateService();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "5",
            IssueProviderConfigId = "repo-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Review,
            AgentSelector = "",
            TimeoutSeconds = 3600
        };

        await service.ConfirmDistributionLabelAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync("repo-1", "5", AgentLabels.InProgress,
                LabelTargetKind.PullRequest, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.Verify(
            l => l.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Never, "labelling issue #5 would label an unrelated issue wherever pull requests are numbered separately");
    }

    [Fact]
    public async Task RevertFailedDistributionAsync_Review_RequeuesThePullRequestNotAnIssue()
    {
        // A review work item created before reviews were keyed by their repository still carries the
        // tracker; its label still belongs on the pull request.
        SetupStandardMocks();
        var service = CreateService();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "5",
            IssueProviderConfigId = "issue-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Review,
            AgentSelector = "",
            TimeoutSeconds = 3600
        };

        await service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync("repo-1", "5", AgentLabels.Next,
                LabelTargetKind.PullRequest, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.Verify(
            l => l.SwapLabelAsync("issue-1", It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never, "a failed review dispatch must not put agent:next on the tracker's issue #5");
    }

    [Fact]
    public async Task ConfirmDistributionLabelAsync_LabelSwapThrows_IsSwallowed()
    {
        // Characterization test: non-OCE exceptions from SwapLabelAsync must not propagate.
        // After migration to TrySwapLabelAsync this behaviour is enforced by the helper.
        SetupStandardMocks();
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider unreachable"));

        var service = CreateService();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "issue-42",
            IssueProviderConfigId = "issue-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 3600
        };

        // Must not throw — label swap failure is non-fatal
        var act = () => service.ConfirmDistributionLabelAsync(request, CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    // TODO: [WARNING] The swallowCancellation:true branch (Pending-enqueue path, DistributeAndFinalizeAsync)
    // has no integration-level test in DispatchOrchestrationServiceTests. The only coverage for
    // SwallowCancellation=true is in LabelServiceExtensionsTests (helper in isolation). A future refactor
    // that drops or misroutes the swallowCancellation argument on the Pending path would not be caught here.
    // Consider adding a test that exercises DistributeAndFinalizeAsync with a Pending-path OCE to lock in
    // the swallowCancellation:true behavior at the DispatchOrchestrationService integration level.
    [Fact]
    public async Task ConfirmDistributionLabelAsync_OcePropagates_WhenCalledViaPublicInterface()
    {
        // Characterization test: OCE propagates from the public ConfirmDistributionLabelAsync
        // (swallowCancellation:false path).
        SetupStandardMocks();
        _mockLabelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var service = CreateService();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "issue-42",
            IssueProviderConfigId = "issue-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 3600
        };

        var act = () => service.ConfirmDistributionLabelAsync(request, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task PrepareAsync_WhenIssueProviderNotFound_ReturnsNull()
    {
        SetupStandardMocks();
        // Override to return null for issue config
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);

        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task PrepareAsync_CreatesRunViaOrchestrationService()
    {
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.CreatedRun.IssueIdentifier.Value.Should().Be("issue-42");
        result.CreatedRun.ProjectId.Should().Be("11110000-0000-0000-0000-000000000001");
        result.CreatedRun.ProjectName.Should().Be("TestProject");
        // Run is no longer registered in the monolith's OrchestratorRunService (Req 1a.1 Option A).
        // The API registers it when POST /api/work-items persists the WorkItem.
        result.CreatedRun.RunId.Should().NotBeNullOrEmpty("dispatch request must carry a RunId for hub routing");
    }

    [Fact]
    public async Task PrepareAsync_WhenExceptionThrown_ReturnsNull()
    {
        SetupStandardMocks();
        // Make issue provider throw
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Throws(new InvalidOperationException("Provider crashed"));

        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task PrepareAsync_IncludesProviderConfigs()
    {
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.ProviderConfigs.Should().NotBeEmpty();
        result.ProviderConfigs.Should().Contain(c => c.Id == "repo-1");
        result.ProviderConfigs.Should().NotContain(c => c.Kind == ProviderKind.Agent,
            "the API builds the agent config from the routed profile when an agent claims the work item");
    }

    // ── IDispatchOrchestrationService interface method tests ───────────────────

    [Theory]
    [InlineData(InitiatedByConstants.Manual, true)]
    [InlineData(InitiatedByConstants.LoopIssue, false)]
    public async Task PrepareDistributionRequestAsync_ShouldRecordTheAcceptance_OnlyWhenAPersonQueuedTheWork(string initiatedBy, bool recorded)
    {
        SetupStandardMocks();
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderConfig { Id = "repo-1", DisplayName = "Repo", ProviderType = "github", Kind = ProviderKind.Repository });
        var request = await CreateService().PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                InitiatedBy = initiatedBy,
                Project = TestProject
            },
            CancellationToken.None);

        request!.AcceptedAt.HasValue.Should().Be(recorded);
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_ReturnsJobDistributionRequest_WithCorrectFields()
    {
        SetupStandardMocks();
        // The repository connection still carries labels: they no longer route the work item (spec 053).
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var request = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "test-user",
                Project = TestProject,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Implementation
            },
            CancellationToken.None);

        request.Should().NotBeNull();
        request!.IssueIdentifier.Value.Should().Be("issue-42");
        request.RepoProviderConfigId.Should().Be("repo-1");
        request.InitiatedBy.Should().Be("test-user");
        request.TaskType.Should().Be(WorkItemTaskType.Implementation);
        request.RunType.Should().Be(PipelineRunType.Implementation);
        request.ProjectId.Should().Be(new Guid("11110000-0000-0000-0000-000000000001"));
        request.ProjectName.Should().Be("TestProject");
        // Spec 053 DD1: the API routes the work item when it creates it; the Scheduler sends no route.
        request.AgentSelector.Should().BeEmpty();
        request.ResolvedProfileId.Should().BeNull();
        request.Route.Should().BeNull();
        request.AgentProviderConfigId.Should().BeNull();
        request.IssueDetail.Should().NotBeNull();
        request.ProviderConfigs.Should().NotBeNullOrEmpty();
        request.PipelineConfiguration.Should().NotBeNull();
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_NonUuidProjectId_SetsProjectIdNull_AndLogsWarning()
    {
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        // Use a project whose Id is a legacy non-UUID string
        var legacyProject = new PipelineProject
        {
            Id = "proj-legacy",
            Name = "LegacyProject",
            Enabled = true
        };

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var request = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "test-user",
                Project = legacyProject,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Implementation
            },
            CancellationToken.None);

        request.Should().NotBeNull();
        // Non-UUID Project.Id must be surfaced as null rather than silently lost
        request!.ProjectId.Should().BeNull("a non-UUID project ID cannot be stored as Guid and is explicitly nulled");
        request.ProjectName.Should().Be("LegacyProject", "ProjectName is stored as string and always preserved");
        // A warning must be logged so operators can detect misconfigured project stores
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<string>(), It.Is<string>(v => v == "proj-legacy")),
            Times.Once);
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_MapsSteeringContent_WhenProjectAndRepoHaveSteeringContent()
    {
        SetupStandardMocks();

        var projectWithSteering = new PipelineProject
        {
            Id = "11110000-0000-0000-0000-000000000001",
            Name = "TestProject",
            Enabled = true,
            SteeringContent = "## Project Instructions\nAlways use structured logging."
        };

        var repoConfigWithoutSteering = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            // SteeringContent now lives on the template (issue #3575)
        };
        // Template carries steering content and required labels (issue #3575)
        var templateWithSteering = new PipelineJobTemplate
        {
            Id = "t-steering-1",
            Name = "SteeringTemplate",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            Enabled = true,
            RequiredLabels = ["dotnet"],
            SteeringContent = "## Repo Instructions\nFollow the decisions in decisions.md.",
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithoutSteering);
        _mockProviderConfigStore
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { repoConfigWithoutSteering });
        _mockProviderConfigStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { templateWithSteering });

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var request = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "test-user",
                Project = projectWithSteering,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Implementation
            },
            CancellationToken.None);

        request.Should().NotBeNull();
        request!.ProjectSteeringContent.Should().Be("## Project Instructions\nAlways use structured logging.");
        request.RepoSteeringContent.Should().Be("## Repo Instructions\nFollow the decisions in decisions.md.");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_LeavesSteeringContentNull_WhenNoSteeringConfigured()
    {
        SetupStandardMocks();

        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var request = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "test-user",
                Project = TestProject,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Implementation
            },
            CancellationToken.None);

        request.Should().NotBeNull();
        request!.ProjectSteeringContent.Should().BeNull();
        request.RepoSteeringContent.Should().BeNull();
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_IncludesReviewSpecificFields()
    {
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "issue-42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "This PR does things",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        result.Should().NotBeNull();
        result!.TaskType.Should().Be(WorkItemTaskType.Review);
        result.RunType.Should().Be(PipelineRunType.Review);
        result.LinkedPullRequest.Should().NotBeNull();
        result.LinkedPullRequest!.Url.Should().Be("https://github.com/org/repo/pull/42");
        result.LinkedPullRequest.BranchName.Should().Be("feature/my-pr");
        result.ReviewPrTargetBranch.Should().Be("main");
        result.ReviewPrDescription.Should().Be("This PR does things");
        result.ReviewPrAuthor.Should().Be("dev-user");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrepareReviewDistributionRequestAsync_CarriesPrAuthorVerified(bool value)
    {
        SetupStandardMocks();
        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "issue-42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "This PR does things",
            PrAuthor = "dev-user",
            PrAuthorVerified = value,
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        result.Should().NotBeNull();
        result!.ReviewPrAuthorVerified.Should().Be(value);
        result.IssueDetail.Should().NotBeNull();
        result.IssueDetail!.IsAuthorVerified.Should().Be(value, "the review's subject is the pull request, whose author was checked");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_LinkedPullRequestNumber_IsThePrNumber()
    {
        // Regression: Number was hardcoded to 0, so CreateBranchStep's merged/closed guard queried PR #0.
        SetupStandardMocks();
        var service = CreateService();
        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "3363",
            PrNumber = 3363,
            PrBranchName = "chore/consolidate-agent-tests",
            PrTitle = "Consolidate agent tests",
            PrUrl = "https://github.com/org/repo/pull/3363",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            InitiatedBy = "review-loop"
        };

        var result = await service.PrepareReviewDistributionRequestAsync(reviewRequest, TestProject, CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedPullRequest.Should().NotBeNull();
        result.LinkedPullRequest!.Number.Should().Be(3363);
        result.IssueIdentifier.Value.Should().Be("3363");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_IdentifiesThePullRequestByItsRepository_AndNeverReadsItFromTheTracker()
    {
        // In GitLab, issue #42 and merge request !42 are different things, so the tracker's #42 is unrelated.
        SetupStandardMocks();
        var tracker = new Mock<IIssueProvider>();
        tracker
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Unrelated issue", Description = "Not the PR", Labels = [] });
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(tracker.Object);
        var service = CreateService();
        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/pages",
            PrTitle = "Add pagination",
            PrDescription = "Pages the API",
            PrAuthor = "dev-user",
            PrUrl = "https://gitlab.example.com/group/repo/-/merge_requests/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        var result = await service.PrepareReviewDistributionRequestAsync(reviewRequest, TestProject, CancellationToken.None);

        result.Should().NotBeNull();
        result!.IssueIdentifier.Value.Should().Be("42");
        result.IssueProviderConfigId.Should().Be("repo-1", "a pull request is identified by its repository and number");
        result.IssueDetail!.Title.Should().Be("Add pagination");
        result.IssueDetail.Description.Should().Be("Pages the API");
        result.IssueDetail.Url.Should().Be(reviewRequest.PrUrl);
        tracker.Verify(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_SetsRunTypeOnInMemoryPipelineRun()
    {
        // Regression test: the in-memory PipelineRun (registered in OrchestratorRunService)
        // must have RunType=Review so that label swaps target PullRequests (not Issues)
        // and the Recent Runs UI shows the correct type badge.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "issue-42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "This PR does things",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        result.Should().NotBeNull();

        // The critical assertion: Run is no longer registered in the monolith's OrchestratorRunService
        // (Req 1a.1 Option A — API owns the in-memory run). The dispatch request carries RunType
        // for the API's PipelineRunFactory.CreateFromWorkItem to use when registering the run there.
        result!.RunType.Should().Be(PipelineRunType.Review,
            "the dispatch request must carry RunType=Review so the API creates the PipelineRun with the correct type");
        result.RunId.Should().NotBeNullOrEmpty("dispatch request must carry RunId for hub routing");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_WhenOrchestrationFails_ReturnsNull()
    {
        SetupStandardMocks();
        // The preparation fails: token vending cannot mint the job's credentials.
        _mockTokenVending
            .Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(), It.IsAny<RepositoryTokenScope>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .ThrowsAsync(new InvalidOperationException("Token vending failed"));

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "issue-42",
            PrNumber = 42,
            PrBranchName = "feature/x",
            PrTitle = "X",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            InitiatedBy = "loop"
        };

        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_PrWithFixesHashN_PopulatesLinkedIssueContexts()
    {
        // Arrange — PR description contains "Fixes #99"; expect linked issue body pre-fetched.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        // Issue provider config for the linked-issue fetch (IssueProviderId = "issue-1").
        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        // Stub GetIssueAsync for the PR itself (identifier "42", fetched by PrepareDispatchCoreAsync)
        // and for the linked issue (#99, fetched by FetchLinkedIssueContextsAsync).
        // TODO: [WARNING] The production code calls `await using var issueProvider = ...CreateIssueProvider(...)`,
        // which invokes DisposeAsync() on this mock. Add `.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask)`
        // to be consistent with other test files (e.g. AgentIssueOperationsTests.cs) and to be safe
        // if strict-mock mode is ever enabled.
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "PR #42",
                Description = "Fixes #99",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "99",
                Title = "Parent Issue",
                Description = "## Requirements\nDo the thing",
                Labels = []
            });
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "Fixes #99",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — LinkedIssueContexts populated with body from referenced issue.
        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().NotBeNullOrEmpty(
            "a PR description with 'Fixes #99' must cause LinkedIssueContexts to be populated");
        result.LinkedIssueContexts!.Should().HaveCount(1);
        result.LinkedIssueContexts[0].Identifier.Should().Be("99");
        result.LinkedIssueContexts[0].Title.Should().Be("Parent Issue");
        result.LinkedIssueContexts[0].Description.Should().NotBeNullOrEmpty(
            "the issue body must be fetched and stored, not just the identifier");
        result.LinkedIssueContexts[0].Description.Should().Be("## Requirements\nDo the thing");
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task PrepareReviewDistributionRequestAsync_LinkedIssue_ByAnOutsideAuthor_ShouldBeGivenOnlyWhenApproved(
        bool isAuthorVerified, bool approved, bool given)
    {
        // Arrange — the linked issue's author was checked by the provider; the context carries the answer.
        SetupStandardMocks();
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderConfig
            {
                Id = "repo-1",
                DisplayName = "Repo",
                ProviderType = "github",
                Kind = ProviderKind.Repository,
                RequiredLabels = ["dotnet"]
            });
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderConfig
            {
                Id = "issue-1",
                DisplayName = "Issue Provider",
                ProviderType = "github",
                Kind = ProviderKind.Issue
            });

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.DisposeAsync())
            .Returns(ValueTask.CompletedTask);
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { Identifier = "42", Title = "PR #42", Description = "Fixes #99", Labels = [], IsAuthorVerified = false });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                Identifier = "99",
                Title = "Parent Issue",
                Description = "## Requirements\nDo the thing",
                Labels = [AgentLabels.Done],
                Url = "https://github.com/org/repo/issues/99",
                IsAuthorVerified = isAuthorVerified
            });
        mockIssueProvider
            .Setup(p => p.GetAcceptanceByUrlAsync("https://github.com/org/repo/issues/99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueAcceptance(approved ? DateTimeOffset.UnixEpoch : null, null));
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "Fixes #99",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await service.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        if (given)
            result!.LinkedIssueContexts.Should().ContainSingle().Which.IsAuthorVerified.Should().Be(isAuthorVerified);
        else
            result!.LinkedIssueContexts.Should().BeNull();
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_PrWithNoClosingKeywords_LinkedIssueContextsIsNull()
    {
        // Arrange — PR description has no closing keywords; expect no issue fetch and null LinkedIssueContexts.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Refactor PR",
                Description = "This PR adds pagination support to the API",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/refactor",
            PrTitle = "Refactor PR",
            PrDescription = "This PR adds pagination support to the API",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — no closing keywords or issue URLs means no linked issue fetches.
        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().BeNullOrEmpty(
            "a PR with no closing-keyword references or issue URLs must not populate LinkedIssueContexts");

        // A review's context comes from the pull request, never from the tracker, so the tracker is
        // only read for linked issues — and a PR without references links none. A CreateIssueProvider
        // call would mean FetchLinkedIssueContextsAsync failed to early-return, or the review read
        // the tracker for its own number.
        _mockProviderFactory.Verify(
            f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()),
            Times.Never,
            "a review never reads the tracker for its pull request, and no references means no linked-issue fetch");

        // Additionally verify that GetIssueAsync was never called for any issue other than the
        // dispatch issue "42" — confirming no linked-issue fetch occurred.
        mockIssueProvider.Verify(
            p => p.GetIssueAsync(It.Is<IssueIdentifier>(id => id.Value != "42"), It.IsAny<CancellationToken>()),
            Times.Never,
            "GetIssueAsync must not be called for any linked issue when there are no closing references or issue URLs");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_IssueFetchFails_ContinuesWithNullLinkedIssueContexts()
    {
        // Arrange — closing keyword present, but GetIssueAsync throws; dispatch must not abort.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        // TODO: [WARNING] Add `.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask)` to this mock.
        // The production code uses `await using var issueProvider = ...CreateIssueProvider(...)` which calls
        // DisposeAsync() on the mock. Consistent with AgentIssueOperationsTests.cs — see review finding.
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "PR #42",
                Description = "Fixes #99",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        // The linked issue fetch throws — simulates 404 or rate-limit.
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("99", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Issue not found"));
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "Fixes #99",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — method returns successfully (dispatch not aborted); LinkedIssueContexts empty.
        result.Should().NotBeNull(
            "a failed linked-issue fetch must not abort the dispatch — it is non-fatal");
        result!.LinkedIssueContexts.Should().BeNullOrEmpty(
            "all linked issue fetches failed so LinkedIssueContexts should be empty/null");
        // TODO: [WARNING] This test does not assert that PipelineTelemetry.DispatchLinkedIssueFetchFailed
        // was incremented. The acceptance criterion requires: "pipeline.dispatch.linked_issues.fetch_failed
        // counter is emitted per non-fatal GetIssueAsync failure." Add a metric assertion here using the
        // project's OTEL test infrastructure (e.g. IMeterFactory listener or TestMeterFactory shim) to
        // verify the counter was incremented once for the failed GetIssueAsync("99") call.
        // TODO: [WARNING] No test asserts that PipelineTelemetry.DispatchLinkedIssuesResolved is emitted
        // with the correct source tag after a successful fetch. Add a test (separate from this failure
        // scenario) that verifies the resolved counter fires with source=closing_keyword or source=issue_url
        // using the OTEL test infrastructure.
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_MoreThanMaxLinkedIssues_CapsAtFive()
    {
        // Arrange — PR description references 7 issues; only the first 5 should be fetched.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Big PR",
                Description = "Fixes #1\nFixes #2\nFixes #3\nFixes #4\nFixes #5\nFixes #6\nFixes #7",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());

        // Stub all 7 possible linked issue fetches.
        for (var i = 1; i <= 7; i++)
        {
            var num = i.ToString();
            mockIssueProvider
                .Setup(p => p.GetIssueAsync(num, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IssueDetail
                {
                    IsAuthorVerified = true,
                    Identifier = num,
                    Title = $"Issue {num}",
                    Description = $"Body of issue {num}",
                    Labels = []
                });
        }

        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/big-pr",
            PrTitle = "Big PR",
            PrDescription = "Fixes #1\nFixes #2\nFixes #3\nFixes #4\nFixes #5\nFixes #6\nFixes #7",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — exactly 5 linked issues returned, not 7.
        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().NotBeNullOrEmpty();
        result.LinkedIssueContexts!.Should().HaveCount(5,
            "FetchLinkedIssueContextsAsync caps linked issue fetches at MaxLinkedIssues=5");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_OneIssueFetchFailsOthersSucceed_ReturnsPartialResults()
    {
        // Arrange — PR references 2 issues; the second fetch throws; only the first should appear.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "PR #42",
                Description = "Fixes #10\nFixes #11",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        // First linked issue succeeds.
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("10", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "10",
                Title = "Issue Ten",
                Description = "Body of issue 10",
                Labels = []
            });
        // Second linked issue throws — simulates 404.
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("11", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Not found"));
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "Fixes #10\nFixes #11",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — dispatch succeeds; the successful fetch is present, the failed one is absent.
        result.Should().NotBeNull(
            "a partially-failed linked-issue batch must not abort dispatch");
        result!.LinkedIssueContexts.Should().NotBeNullOrEmpty(
            "at least one linked issue was fetched successfully");
        result.LinkedIssueContexts!.Should().HaveCount(1,
            "only the successful fetch should be included; the failed fetch is skipped");
        result.LinkedIssueContexts[0].Identifier.Should().Be("10");
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_PrBodyWithIssueUrlOnly_PopulatesLinkedIssueContexts()
    {
        // Arrange — PR description contains a GitHub issue URL but NO closing keyword.
        // FetchLinkedIssueContextsAsync must call ParseIssueUrls, find issue 99, and fetch it.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockIssueProvider = new Mock<IIssueProvider>();
        // DisposeAsync must be configured — production code uses `await using var issueProvider = ...`
        // which calls DisposeAsync() on this mock. Required for consistency with project mock pattern.
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "PR #42",
                Description = "See https://github.com/Chemsorly/coding-agent-automation/issues/99 for context.",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "99",
                Title = "Linked Issue",
                Description = "## Requirements\nImplement the feature",
                Labels = []
            });
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "See https://github.com/Chemsorly/coding-agent-automation/issues/99 for context.",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — URL-only path must populate LinkedIssueContexts.
        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().NotBeNullOrEmpty(
            "a PR description with a GitHub issue URL must cause LinkedIssueContexts to be populated");
        result.LinkedIssueContexts!.Should().HaveCount(1);
        result.LinkedIssueContexts[0].Identifier.Should().Be("99");
        result.LinkedIssueContexts[0].Title.Should().Be("Linked Issue");
        result.LinkedIssueContexts[0].Description.Should().Be("## Requirements\nImplement the feature");
        // TODO: [WARNING] This test does not verify GetIssueAsync("99") was called exactly once.
        // HaveCount(1) only constrains the result list, not the number of provider calls — a double-fetch
        // would still pass. Add: mockIssueProvider.Verify(p => p.GetIssueAsync(It.Is<IssueIdentifier>(
        //   id => id.Value == "99"), It.IsAny<CancellationToken>()), Times.Once) to prevent a future
        // regression where the same issue is fetched twice.
        // TODO: [WARNING] This test exercises ParseIssueUrls only via PrDescription. Production code also
        // calls ParseIssueUrls(reviewRequest.PrTitle, urlIssueNumbers). A test covering a URL in PrTitle
        // would ensure a future refactor that drops the PrTitle call is caught by the test suite.
    }

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_PrBodyWithIssueUrlAndClosingKeyword_DeduplicatesLinkedIssueContexts()
    {
        // Arrange — PR description has both "Fixes #99" and a URL to issue 99.
        // The combined HashSet must deduplicate — only one fetch should occur.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            DisplayName = "Issue Provider",
            ProviderType = "github",
            Kind = ProviderKind.Issue
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("issue-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "PR #42",
                Description = "Fixes #99\nSee https://github.com/org/repo/issues/99 for details.",
                Labels = []
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "99",
                Title = "Parent Issue",
                Description = "## Requirements\nDo the thing",
                Labels = []
            });
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = "42",
            PrNumber = 42,
            PrBranchName = "feature/my-pr",
            PrTitle = "My PR",
            PrDescription = "Fixes #99\nSee https://github.com/org/repo/issues/99 for details.",
            PrAuthor = "dev-user",
            PrUrl = "https://github.com/org/repo/pull/42",
            PrTargetBranch = "main",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "review-loop"
        };

        // Act
        var result = await iface.PrepareReviewDistributionRequestAsync(
            reviewRequest, TestProject, CancellationToken.None);

        // Assert — deduplication must produce exactly 1 entry, not 2.
        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().NotBeNullOrEmpty();
        result.LinkedIssueContexts!.Should().HaveCount(1,
            "issue 99 appears as both a closing keyword and a URL — combined set must deduplicate");
        result.LinkedIssueContexts[0].Identifier.Should().Be("99");

        // Verify GetIssueAsync("99") was called exactly once — no double-fetch.
        mockIssueProvider.Verify(
            p => p.GetIssueAsync(It.Is<IssueIdentifier>(id => id.Value == "99"), It.IsAny<CancellationToken>()),
            Times.Once,
            "deduplication must prevent fetching the same issue number twice");
    }

    [Fact]
    public async Task PrepareDecompositionDistributionRequestAsync_ReturnsRequestWithDecompositionFields()
    {
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        // Mock issue provider for the epic
        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("epic-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "epic-1",
                Title = "Epic: Build the thing",
                Description = "## Requirements\nBuild all the things",
                Labels = ["agent:next"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("epic-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var result = await iface.PrepareDecompositionDistributionRequestAsync(
            new DecompositionDispatchOrchestrationRequest
            {
                EpicIdentifier = "epic-1",
                EpicTitle = "Epic: Build the thing",
                PhaseType = PipelineRunType.Decomposition,
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                InitiatedBy = "decomp-loop",
                Project = TestProject
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.TaskType.Should().Be(WorkItemTaskType.Decomposition);
        result.RunType.Should().Be(PipelineRunType.Decomposition);
        result.DecompositionSource.Should().Be("template-level", "TestProject has no epic tracker, so this is a repo epic");
        result.ProjectContext.Should().BeNull("a repo epic may only create sub-issues in its own tracker");
        result.IssueIdentifier.Value.Should().Be("epic-1");
    }

    [Fact]
    public async Task PrepareDecompositionDistributionRequestAsync_EpicInProjectEpicTracker_GetsTheProjectsRepoList()
    {
        SetupStandardMocks();
        SetupEpicInTracker("epic-1");
        _mockProviderConfigStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ScopeTemplate("t-api", "issue-api", "repo-1"), ScopeTemplate("t-web", "issue-web", "repo-web") });
        var project = TestProject with { EpicIssueProviderId = "issue-1", TemplateIds = ["t-api", "t-web"] };

        DispatchOrchestrationService iface = CreateService();
        var result = await iface.PrepareDecompositionDistributionRequestAsync(
            EpicRequest("epic-1", issueProviderId: "issue-1", project), CancellationToken.None);

        result.Should().NotBeNull();
        result!.DecompositionSource.Should().Be("project-level");
        result.ProjectContext.Should().NotBeNull();
        result.ProjectContext!.Repositories.Select(r => r.IssueProviderId).Should().Equal("issue-api", "issue-web");
    }

    [Fact]
    public async Task PrepareDecompositionDistributionRequestAsync_EpicInTemplateTrackerOfMultiRepoProject_GetsNoRepoList()
    {
        SetupStandardMocks();
        SetupEpicInTracker("epic-1");
        _mockProviderConfigStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ScopeTemplate("t-api", "issue-1", "repo-1"), ScopeTemplate("t-web", "issue-web", "repo-web") });
        var project = TestProject with { EpicIssueProviderId = "issue-epics", TemplateIds = ["t-api", "t-web"] };

        DispatchOrchestrationService iface = CreateService();
        var result = await iface.PrepareDecompositionDistributionRequestAsync(
            EpicRequest("epic-1", issueProviderId: "issue-1", project), CancellationToken.None);

        result.Should().NotBeNull();
        result!.DecompositionSource.Should().Be("template-level");
        result.ProjectContext.Should().BeNull("a repo epic stays in its own tracker even in a multi-repo project");
    }

    [Fact]
    public void BuildRepositoryTargets_KeepsProjectOrder_SkipsDisabledDuplicateAndEmptyNames()
    {
        var project = TestProject with { TemplateIds = ["t3", "t1", "t2", "t4", "t5", "t7"] };
        var templates = new[]
        {
            ScopeTemplate("t1", "issue-1", "repo-1") with { Name = "api" },
            ScopeTemplate("t2", "issue-2", "repo-2") with { Name = "api" },            // duplicate name: the earlier t1 keeps it
            ScopeTemplate("t3", "issue-3", "repo-3") with { Name = "web" },
            ScopeTemplate("t4", "issue-4", "repo-4") with { Name = "owner/repo" },     // routing keys may contain '/'
            ScopeTemplate("t5", "issue-5", "repo-5") with { Name = "docs", Enabled = false },
            ScopeTemplate("t6", "issue-6", "repo-6") with { Name = "other-project" },  // not in the project
            ScopeTemplate("t7", "issue-7", "repo-7") with { Name = " " }               // no usable routing key
        };

        var targets = DispatchInfrastructure.BuildRepositoryTargets(project, templates, Serilog.Core.Logger.None);

        targets.Select(t => t.TemplateName).Should().Equal("web", "api", "owner/repo");
        targets.Select(t => t.IssueProviderId).Should().Equal("issue-3", "issue-1", "issue-4");
    }

    [Fact]
    public void OtherRepositories_LeavesOutTheRunsOwnRepositoryAndListsEachRepositoryOnce()
    {
        // The project review clones the project's other repositories; the run's own one is the workspace itself
        var project = TestProject with { TemplateIds = ["t1", "t2", "t3", "t4"] };
        var templates = new[]
        {
            ScopeTemplate("t1", "issue-1", "repo-api") with { Name = "api" },
            ScopeTemplate("t2", "issue-2", "repo-web") with { Name = "web" },
            ScopeTemplate("t3", "issue-3", "repo-api") with { Name = "api-docs" },   // same repository as t1
            ScopeTemplate("t4", "issue-4", "repo-old") with { Name = "old", Enabled = false }
        };

        var others = DispatchInfrastructure.OtherRepositories(project, templates, "repo-web", Serilog.Core.Logger.None);

        others.Select(r => (r.TemplateName, r.RepoProviderId)).Should().Equal(("api", "repo-api"));
    }

    private static PipelineJobTemplate ScopeTemplate(string id, string issueProviderId, string repoProviderId) => new()
    {
        Id = id,
        Name = id,
        IssueProviderId = issueProviderId,
        RepoProviderId = repoProviderId,
        Enabled = true,
        DecompositionEnabled = true
    };

    private static DecompositionDispatchOrchestrationRequest EpicRequest(
        string epicId, string issueProviderId, PipelineProject project) => new()
        {
            EpicIdentifier = epicId,
            EpicTitle = "Epic",
            PhaseType = PipelineRunType.Decomposition,
            IssueProviderId = issueProviderId,
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            InitiatedBy = "decomp-loop",
            Project = project
        };

    private void SetupEpicInTracker(string epicId)
    {
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderConfig
            {
                Id = "repo-1",
                DisplayName = "Repo",
                ProviderType = "github",
                Kind = ProviderKind.Repository,
                RequiredLabels = ["dotnet"]
            });

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync(epicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = epicId,
                Title = "Epic",
                Description = "## Requirements\nSplit it",
                Labels = ["agent:epic-approved"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync(epicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);
    }

    [Fact]
    public async Task PrepareDecompositionDistributionRequestAsync_SetsRunTypeOnInMemoryPipelineRun()
    {
        // Regression test: the in-memory PipelineRun must carry the correct RunType
        // so label swaps target Issues (not PRs) and history shows the correct badge.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("epic-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "epic-2",
                Title = "Epic: Decompose",
                Description = "## Requirements\nDecompose the thing",
                Labels = ["agent:next"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("epic-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var result = await iface.PrepareDecompositionDistributionRequestAsync(
            new DecompositionDispatchOrchestrationRequest
            {
                EpicIdentifier = "epic-2",
                EpicTitle = "Epic: Decompose",
                PhaseType = PipelineRunType.DecompositionAnalysis,
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                InitiatedBy = "decomp-loop",
                Project = TestProject
            },
            CancellationToken.None);

        result.Should().NotBeNull();

        // Run is no longer registered in the monolith's OrchestratorRunService (Req 1a.1 Option A).
        // The API registers it when POST /api/work-items persists the WorkItem.
        // The dispatch request still carries the RunId for hub routing.
        result!.RunId.Should().NotBeNullOrEmpty("dispatch request must carry RunId for hub routing");
        result.RunType.Should().Be(PipelineRunType.DecompositionAnalysis,
            "the PrepareDecompositionDistributionRequestAsync must propagate the correct decomposition phase RunType");
    }

    [Fact]
    public async Task PrepareDecompositionDistributionRequestAsync_WhenOrchestrationFails_ReturnsNull()
    {
        SetupStandardMocks();
        // Issue provider throws
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Throws(new InvalidOperationException("boom"));

        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var result = await iface.PrepareDecompositionDistributionRequestAsync(
            new DecompositionDispatchOrchestrationRequest
            {
                EpicIdentifier = "epic-1",
                EpicTitle = "Epic Title",
                PhaseType = PipelineRunType.Decomposition,
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                InitiatedBy = "loop",
                Project = TestProject
            },
            CancellationToken.None);

        result.Should().BeNull();
    }

    // ── Triage preparation ─────────────────────────────────────────────────────

    /// <summary>Every identity field has its own value, so that two swapped values fail a test.</summary>
    private static TriageDispatchOrchestrationRequest TriageRequest(
        PipelineProject project, string repoProviderId = "repo-1") => new()
        {
            IssueIdentifier = "issue-42",
            IssueProviderId = "issue-1",
            RepoProviderId = repoProviderId,
            BrainProviderId = "brain-1",
            InitiatedBy = "triage-tester",
            Project = project
        };

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_ReturnsATriageRequestForTheIssueAndProviders()
    {
        SetupStandardMocks();
        // A brain that is not found is skipped without an error, so it is stored here to show up in the provider configs
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            DisplayName = "Brain",
            ProviderType = "github",
            Kind = ProviderKind.Repository
        };
        _mockProviderConfigStore
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { TestRepoConfig, brainConfig });
        var service = CreateService();

        var result = await service.PrepareTriageDistributionRequestAsync(
            TriageRequest(TestProject), CancellationToken.None);

        result.Should().NotBeNull();
        result!.TaskType.Should().Be(WorkItemTaskType.Triage);
        result.RunType.Should().Be(PipelineRunType.Triage);
        result.IssueIdentifier.Value.Should().Be("issue-42");
        result.IssueProviderConfigId.Should().Be("issue-1");
        result.RepoProviderConfigId.Should().Be("repo-1");
        result.BrainProviderConfigId.Should().Be("brain-1");
        result.PipelineProviderConfigId.Should().BeNull("a triage has no CI provider");
        result.InitiatedBy.Should().Be("triage-tester");
        result.ProviderConfigs!.Select(c => c.Id).Should().Equal("repo-1", "brain-1");
    }

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_VendsAReadOnlyRepositoryToken()
    {
        SetupStandardMocks();
        var service = CreateService();
        using var cts = new CancellationTokenSource();

        await service.PrepareTriageDistributionRequestAsync(TriageRequest(TestProject), cts.Token);

        _mockTokenVending.Verify(
            t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), "repo-1",
                RepositoryTokenScope.Read, cts.Token, It.IsAny<IReadOnlySet<string>?>()),
            Times.Once);
        _mockTokenVending.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_IssueInATemplatesOwnTracker_ListsEveryRepositoryOfTheProject()
    {
        SetupStandardMocks();
        _mockProviderConfigStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ScopeTemplate("t-api", "issue-1", "repo-1"), ScopeTemplate("t-web", "issue-web", "repo-web") });
        // The issue is not in the project's epic tracker: a decomposition would get no repository list here
        var project = TestProject with { EpicIssueProviderId = "issue-epics", TemplateIds = ["t-api", "t-web"] };
        var service = CreateService();

        var result = await service.PrepareTriageDistributionRequestAsync(TriageRequest(project), CancellationToken.None);

        result.Should().NotBeNull();
        result!.ProjectContext.Should().NotBeNull();
        result.ProjectContext!.ProjectName.Should().Be("TestProject");
        result.ProjectContext.Repositories.Select(r => (r.TemplateName, r.IssueProviderId, r.RepoProviderId))
            .Should().Equal(("t-api", "issue-1", "repo-1"), ("t-web", "issue-web", "repo-web"));
    }

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_UnknownRepositoryProvider_ReturnsNull()
    {
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareTriageDistributionRequestAsync(
            TriageRequest(TestProject, repoProviderId: "repo-unknown"), CancellationToken.None);

        result.Should().BeNull();
        // The preparation failed at the repository lookup, before any token was vended
        _mockProviderConfigStore.Verify(
            s => s.GetProviderConfigByIdAsync("repo-unknown", ProviderKind.Repository, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockTokenVending.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_NullRequest_Throws()
    {
        SetupStandardMocks();
        var service = CreateService();

        var act = () => service.PrepareTriageDistributionRequestAsync(null!, CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentNullException>()).WithParameterName("request");
    }

    [Fact]
    public async Task PrepareTriageDistributionRequestAsync_NullProject_Throws()
    {
        SetupStandardMocks();
        var service = CreateService();
        var withoutProject = TriageRequest(null!);
        // PrepareAsync checks InitiatedBy before the project, so only the triage method's own check
        // still names the project here
        var withoutProjectAndInitiator = withoutProject with { InitiatedBy = null! };

        foreach (var request in new[] { withoutProject, withoutProjectAndInitiator })
        {
            var act = () => service.PrepareTriageDistributionRequestAsync(request, CancellationToken.None);

            (await act.Should().ThrowAsync<ArgumentNullException>()).WithParameterName("request.Project");
        }
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_PropagatesPipelineProviderId_ToPipelineProviderConfigId()
    {
        // Arrange — mirrors PrepareDistributionRequestAsync_ReturnsJobDistributionRequest_WithCorrectFields
        // but passes a non-null PipelineProviderId and asserts it reaches JobDistributionRequest.
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        // Pipeline provider config — needed because BuildAgentProviderConfigsAsync loads all
        // Pipeline-kind configs when pipelineProviderId is non-null.
        // TODO: Do NOT remove this mock setup. Without it, LoadProviderConfigsAsync(Pipeline) returns
        // null/throws and PrepareDistributionRequestAsync returns null before reaching the
        // PipelineProviderConfigId assignment — meaning the test would fail for the wrong reason
        // (provider-resolution failure) rather than catching the propagation bug this test exists
        // to detect. If the setup is removed, the test still fails but silently stops covering
        // the acceptance criterion. The request.Should().NotBeNull() assertion below will surface
        // this: a null request means the mock is missing, not that PipelineProviderConfigId is unset.
        var pipelineConfig = new ProviderConfig
        {
            Id = "pipeline-provider-1",
            DisplayName = "Pipeline Provider",
            ProviderType = "github_actions",
            Kind = ProviderKind.Pipeline
        };
        _mockProviderConfigStore
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { pipelineConfig });

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        // Act
        var request = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = "pipeline-provider-1",
                InitiatedBy = "loop",
                Project = TestProject,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Implementation
            },
            CancellationToken.None);

        // Assert — PipelineProviderId must flow through PrepareCoreAsync onto PipelineRun and then
        // into JobDistributionRequest.PipelineProviderConfigId via MapToRequest.
        request.Should().NotBeNull();
        request!.PipelineProviderConfigId.Should().Be("pipeline-provider-1");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_RunTrackedByOrchestratorRunService()
    {
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var result = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "loop",
                Project = TestProject
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        // Run is no longer registered in the monolith's OrchestratorRunService (Req 1a.1 Option A).
        // The API registers it when POST /api/work-items persists the WorkItem.
        var activeRuns = _runService.GetActiveRuns();
        activeRuns.Should().NotContain(r => r.IssueIdentifier == "issue-42",
            "the monolith no longer registers runs locally; runs are owned by the API (Req 1a.1)");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_WithNonDefaultRunType_SetsRunTypeOnInMemoryRun()
    {
        // Coverage: the generic dispatch path must also propagate non-default runType
        // to the in-memory PipelineRun (not just Review/Decomposition-specific methods).
        SetupStandardMocks();
        var repoConfigWithLabels = new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Repo",
            ProviderType = "github",
            Kind = ProviderKind.Repository,
            RequiredLabels = ["dotnet"]
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("repo-1", ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoConfigWithLabels);

        var service = CreateService();
        DispatchOrchestrationService iface = service;

        var result = await iface.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = "issue-42",
                IssueProviderId = "issue-1",
                RepoProviderId = "repo-1",
                BrainProviderId = null,
                PipelineProviderId = null,
                InitiatedBy = "loop",
                Project = TestProject,
                TaskType = WorkItemTaskType.Implementation,
                RunType = PipelineRunType.Review // non-default to exercise the threading
            },
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.RunType.Should().Be(PipelineRunType.Review);

        // Run is no longer registered in the monolith's OrchestratorRunService (Req 1a.1 Option A).
        // The dispatch request still carries the RunType for hub routing / history display.
        result.RunId.Should().NotBeNullOrEmpty("dispatch request must carry RunId for hub routing");
    }

    // ── MCP servers ────────────────────────────────────────────────────────────

    [Fact]
    public async Task PrepareAsync_McpServers_AreTheProjects_TheProfilesJoinAtClaim()
    {
        // Spec 053: the profile is known once the API routes the work item; the enricher adds its MCP servers to the
        // project's when an agent claims it.
        SetupStandardMocks();
        var projectWithMcp = TestProject with
        {
            McpServers = [new McpServerConfig { Name = "sonarqube-mcp", Type = "stdio", Command = "uvx" }]
        };
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: null,
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: projectWithMcp),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.McpServers.Should().ContainSingle().Which.Name.Should().Be("sonarqube-mcp");
    }

    // ── BuildLocalRun characterization tests ──────────────────────────────────
    // These tests lock in the field values produced by each RunType arm of BuildLocalRun.
    // They must pass against existing code before any refactoring is applied.
    // The RunType assertions are load-bearing: CreateImplementation and CreateReview have no
    // RunType guard (unlike CreateDecomposition), so a wrong factory/RunType pairing would
    // produce a silently mistyped run that only these assertions will catch.

    [Fact]
    public async Task BuildLocalRun_ReviewRunType_SetsCreatedRunFieldsCorrectly()
    {
        // Characterization test: Review arm must set RunType=Review and propagate all shared fields.
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: "brain-42",
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject,
                RunType: PipelineRunType.Review),
            CancellationToken.None);

        result.Should().NotBeNull();
        var run = result!.CreatedRun;
        run.RunType.Should().Be(PipelineRunType.Review,
            "Review arm must set RunType=Review on the created run");
        run.IssueIdentifier.Value.Should().Be("issue-42");
        run.IssueProviderConfigId.Should().Be("issue-1");
        run.RepoProviderConfigId.Should().Be("repo-1");
        run.InitiatedBy.Should().Be("loop");
        run.AgentProviderConfigId.Should().BeNull(
            "the API routes the work item to a profile when it creates it (spec 053 DD1)");
        run.BrainProviderConfigId.Should().Be("brain-42",
            "BrainProviderConfigId is load-bearing — AgentHubFacade reads it back for token refresh");
    }

    [Fact]
    public async Task BuildLocalRun_DecompositionRunType_SetsCreatedRunFieldsCorrectly()
    {
        // Characterization test: Decomposition arm must set RunType=Decomposition and propagate all shared fields.
        // TODO: The SetupStandardMocks() call below already configures CreateIssueProvider; the
        // subsequent override replaces it (last Moq Setup wins). This creates implicit coupling:
        // if SetupStandardMocks is ever changed to no longer configure CreateIssueProvider, the
        // override becomes a no-op and the test may silently break. Consider removing the
        // SetupStandardMocks() call and configuring all mocks explicitly here instead.
        SetupStandardMocks();

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "issue-42",
                Title = "Test Issue",
                Description = "## Requirements\nDo the thing",
                Labels = ["agent:next"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: "brain-42",
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject,
                RunType: PipelineRunType.Decomposition),
            CancellationToken.None);

        result.Should().NotBeNull();
        var run = result!.CreatedRun;
        run.RunType.Should().Be(PipelineRunType.Decomposition,
            "Decomposition arm must set RunType=Decomposition on the created run");
        run.IssueIdentifier.Value.Should().Be("issue-42");
        run.IssueProviderConfigId.Should().Be("issue-1");
        run.RepoProviderConfigId.Should().Be("repo-1");
        run.InitiatedBy.Should().Be("loop");
        run.AgentProviderConfigId.Should().BeNull();
        run.BrainProviderConfigId.Should().Be("brain-42");
    }

    [Fact]
    public async Task BuildLocalRun_DecompositionAnalysisRunType_SetsCreatedRunFieldsCorrectly()
    {
        // Characterization test: DecompositionAnalysis arm must set RunType=DecompositionAnalysis and propagate all shared fields.
        // TODO: The SetupStandardMocks() call below already configures CreateIssueProvider; the
        // subsequent override replaces it (last Moq Setup wins). This creates implicit coupling:
        // if SetupStandardMocks is ever changed to no longer configure CreateIssueProvider, the
        // override becomes a no-op and the test may silently break. Consider removing the
        // SetupStandardMocks() call and configuring all mocks explicitly here instead.
        SetupStandardMocks();

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider
            .Setup(p => p.GetIssueAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "issue-42",
                Title = "Test Issue",
                Description = "## Requirements\nDo the thing",
                Labels = ["agent:next"]
            });
        mockIssueProvider
            .Setup(p => p.ListCommentsAsync("issue-42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mockIssueProvider.Object);

        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: "brain-42",
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject,
                RunType: PipelineRunType.DecompositionAnalysis),
            CancellationToken.None);

        result.Should().NotBeNull();
        var run = result!.CreatedRun;
        run.RunType.Should().Be(PipelineRunType.DecompositionAnalysis,
            "DecompositionAnalysis arm must set RunType=DecompositionAnalysis on the created run");
        run.IssueIdentifier.Value.Should().Be("issue-42");
        run.IssueProviderConfigId.Should().Be("issue-1");
        run.RepoProviderConfigId.Should().Be("repo-1");
        run.InitiatedBy.Should().Be("loop");
        run.AgentProviderConfigId.Should().BeNull();
        run.BrainProviderConfigId.Should().Be("brain-42");
    }

    [Fact]
    public async Task BuildLocalRun_ImplementationRunType_SetsCreatedRunFieldsCorrectly()
    {
        // Characterization test: Implementation (default) arm must set RunType=Implementation and propagate all shared fields.
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: "brain-42",
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject,
                RunType: PipelineRunType.Implementation),
            CancellationToken.None);

        result.Should().NotBeNull();
        var run = result!.CreatedRun;
        // TODO: This RunType assertion is near-tautological. PipelineRunType.Implementation is the
        // zero-value of the enum (= 0) and also the default of PipelineRunCreationParams.RunType,
        // so the assertion passes even if Build() accidentally omits RunType entirely. A stronger
        // guard would be a separate test that passes a non-zero RunType that falls through the _ =>
        // arm (e.g. a future enum value) and asserts it is remapped to Implementation, which would
        // fail if Build() stopped hardcoding PipelineRunType.Implementation.
        run.RunType.Should().Be(PipelineRunType.Implementation,
            "Implementation (default) arm must set RunType=Implementation on the created run");
        run.IssueIdentifier.Value.Should().Be("issue-42");
        run.IssueProviderConfigId.Should().Be("issue-1");
        run.RepoProviderConfigId.Should().Be("repo-1");
        run.InitiatedBy.Should().Be("loop");
        run.AgentProviderConfigId.Should().BeNull();
        run.BrainProviderConfigId.Should().Be("brain-42");
    }

    [Fact]
    public async Task BuildLocalRun_WithBrainProviderSet_PropagatesItToCreatedRun()
    {
        // Characterization test: BrainProviderConfigId is load-bearing — AgentHubFacade reads it
        // back out of the WorkItem payload to answer RequestTokenRefresh(ProviderKind.Brain).
        // Verifies that a non-null BrainProviderId flows through BuildLocalRun to CreatedRun.
        // TODO: This test is largely redundant with BuildLocalRun_ImplementationRunType_SetsCreatedRunFieldsCorrectly,
        // which already asserts BrainProviderConfigId with a different literal. The only additional
        // value here is using "brain-provider-99" vs "brain-42", guarding against a hardcoded
        // value regression. Consider folding this unique assertion into the Implementation test
        // and removing this test to reduce duplication.
        SetupStandardMocks();
        var service = CreateService();

        var result = await service.PrepareAsync(
            new OrchestratorPreparationRequest(
                IssueIdentifier: "issue-42",
                IssueProviderId: "issue-1",
                RepoProviderId: "repo-1",
                BrainProviderId: "brain-provider-99",
                PipelineProviderId: null,
                InitiatedBy: "loop",
                Project: TestProject),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.CreatedRun.BrainProviderConfigId.Should().Be("brain-provider-99",
            "BrainProviderConfigId must be propagated from request.BrainProviderId through BuildLocalRun to CreatedRun");
    }
}

/// <summary>
/// Tests for <see cref="DispatchOrchestrationService.RevertFailedDistributionAsync"/>.
/// Validates that distribution failure cleanup reverts the label and removes the dangling run.
/// </summary>
public class DispatchOrchestrationService_RevertFailedDistributionTests
{
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<ILogger> _mockLogger = new();
    private readonly OrchestratorRunService _runService;
    private readonly DispatchOrchestrationService _service;

    public DispatchOrchestrationService_RevertFailedDistributionTests()
    {
        _runService = new OrchestratorRunService(_mockLogger.Object);

        var mockConfigStore = new Mock<IConfigurationStore>();
        var mockProviderFactory = new Mock<IProviderFactory>();
        var mockTokenVending = new Mock<ITokenVendingService>();
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(),
            new ReviewerResolver(),
            mockConfigStore.Object);

        _service = new DispatchOrchestrationService(
            new DispatchOrchestrationServiceDependencies(
                new DispatchInfrastructure(
                    mockTokenVending.Object, mockProviderFactory.Object,
                    _mockLabelService.Object, resolution),
                new Mock<IWorkDistributor>().Object,
                mockConfigStore.Object),
            _mockLogger.Object);
    }

    [Fact]
    public async Task RevertFailedDistribution_SwapsLabelBackToNext()
    {
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#10",
            IssueProviderConfigId = "ipc-1",
            RepoProviderConfigId = "rpc-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-1", "owner/repo#10", AgentLabels.Next,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RevertFailedDistribution_Triage_SwapsLabelBackToTriage_NeverToNext()
    {
        // A failed triage dispatch must not turn the bug report into an implementation run
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "431",
            IssueProviderConfigId = "ipc-1",
            RepoProviderConfigId = "rpc-1",
            InitiatedBy = InitiatedByConstants.LoopTriage,
            TaskType = WorkItemTaskType.Triage,
            RunType = PipelineRunType.Triage,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-1", "431", AgentLabels.Triage, LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.Verify(
            s => s.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), AgentLabels.Next, It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RevertFailedDistribution_RemovesDanglingRun()
    {
        // After Req 1a.1 Option A, the monolith no longer manages in-memory runs.
        // Runs are owned by the API's OrchestratorRunService.
        // RevertFailedDistributionAsync now only reverts the label — there is no local run to remove.
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#20",
            IssueProviderConfigId = "ipc-2",
            RepoProviderConfigId = "rpc-2",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        // Act — should not throw; only label revert happens
        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        // Assert: label was reverted
        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-2", "owner/repo#20", AgentLabels.Next,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);

        // Assert: no run was ever registered in the local _runService (monolith is no longer authoritative)
        _runService.GetActiveRuns().Should().BeEmpty(
            "monolith no longer registers runs locally; run cleanup happens in the API (Req 1a.1)");
    }

    [Fact]
    public async Task RevertFailedDistribution_LabelSwapFailure_DoesNotThrow()
    {
        _mockLabelService
            .Setup(s => s.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(), It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Provider unreachable"));

        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#30",
            IssueProviderConfigId = "ipc-3",
            RepoProviderConfigId = "rpc-3",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        // Should not throw
        var exception = await Record.ExceptionAsync(() => _service.RevertFailedDistributionAsync(request, CancellationToken.None));
        exception.Should().BeNull();

        _mockLabelService.Verify(
            s => s.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(),
                It.IsAny<string>(), It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RevertFailedDistribution_NoMatchingRun_DoesNotThrow()
    {
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#999",
            IssueProviderConfigId = "ipc-nonexistent",
            RepoProviderConfigId = "rpc-x",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        // Should not throw even with no matching run
        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-nonexistent", "owner/repo#999", AgentLabels.Next,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RevertFailedDistribution_OcePropagates_AfterMigration()
    {
        // Characterization test for the behaviour change introduced by migrating to TrySwapLabelAsync:
        // the old catch (Exception ex) with no filter swallowed OCE; after migration with
        // swallowCancellation:false, OCE propagates to the caller.
        // This is the correct behaviour — if the dispatch token is cancelled, the revert should stop.
        _mockLabelService
            .Setup(s => s.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#40",
            IssueProviderConfigId = "ipc-4",
            RepoProviderConfigId = "rpc-4",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        var act = () => _service.RevertFailedDistributionAsync(request, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task RevertFailedDistribution_DecompositionAnalysis_SwapsLabelBackToEpic()
    {
        // AC: A failed POST /api/work-items for a DecompositionAnalysis candidate leaves the epic
        // with agent:epic — not agent:next.
        // TODO: [WARNING] No test covers the default (non-epic) RunType case. There is no assertion
        // that RunType = PipelineRunType.Implementation (or similar) produces agent:next. The existing
        // characterisation test (RevertFailedDistribution_OcePropagates_AfterMigration) omits RunType,
        // so it relies on the default(PipelineRunType) value hitting the switch's _ arm by accident.
        // Add a test with an explicitly set RunType = PipelineRunType.Implementation verifying
        // agent:next is returned. See review findings (TestQualityReviewer, line 2634).
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#50",
            IssueProviderConfigId = "ipc-epic",
            RepoProviderConfigId = "rpc-epic",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Decomposition,
            RunType = PipelineRunType.DecompositionAnalysis,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-epic", "owner/repo#50", AgentLabels.Epic,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task RevertFailedDistribution_Decomposition_SwapsLabelBackToEpicApproved()
    {
        // AC: A failed POST /api/work-items for a Decomposition (Phase 2) candidate leaves the epic
        // with agent:epic-approved — not agent:next.
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#51",
            IssueProviderConfigId = "ipc-epic-approved",
            RepoProviderConfigId = "rpc-epic-approved",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Decomposition,
            RunType = PipelineRunType.Decomposition,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600
        };

        await _service.RevertFailedDistributionAsync(request, CancellationToken.None);

        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-epic-approved", "owner/repo#51", AgentLabels.EpicApproved,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }
}

/// <summary>
/// Tests for <see cref="DispatchOrchestrationService.DistributeAndFinalizeAsync"/>.
/// Validates the unified distribute → confirm/revert lifecycle.
/// </summary>
public class DispatchOrchestrationService_DistributeAndFinalizeTests
{
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<IWorkDistributor> _mockWorkDistributor = new();
    private readonly Mock<ILogger> _mockLogger = new();
    private readonly OrchestratorRunService _runService;
    private readonly DispatchOrchestrationService _service;

    private static readonly JobDistributionRequest TestRequest = new()
    {
        IssueIdentifier = "owner/repo#42",
        IssueProviderConfigId = "ipc-1",
        RepoProviderConfigId = "rpc-1",
        InitiatedBy = "loop",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = "dotnet",
        TimeoutSeconds = 3600
    };

    public DispatchOrchestrationService_DistributeAndFinalizeTests()
    {
        _runService = new OrchestratorRunService(_mockLogger.Object);

        var mockConfigStore = new Mock<IConfigurationStore>();
        var mockProviderFactory = new Mock<IProviderFactory>();
        var mockTokenVending = new Mock<ITokenVendingService>();
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(),
            new ReviewerResolver(),
            mockConfigStore.Object);

        _service = new DispatchOrchestrationService(
            new DispatchOrchestrationServiceDependencies(
                new DispatchInfrastructure(
                    mockTokenVending.Object, mockProviderFactory.Object,
                    _mockLabelService.Object, resolution),
                _mockWorkDistributor.Object,
                mockConfigStore.Object),
            _mockLogger.Object);
    }

    [Fact]
    public async Task DistributeAndFinalizeAsync_WhenDistributeSucceeds_ConfirmsLabel()
    {
        _mockWorkDistributor.Setup(w => w.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(true, "work-1", null, Queued: false));

        var outcome = await _service.DistributeAndFinalizeAsync(TestRequest, CancellationToken.None);

        outcome.Success.Should().BeTrue();
        outcome.Queued.Should().BeFalse();
        outcome.ErrorMessage.Should().BeNull();

        // Confirm label was swapped to agent:state:in-progress
        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-1", "owner/repo#42", AgentLabels.InProgress,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>Spec 062 DD3: the tracker may be another team's by now; its loop would start a run on agent:next.</summary>
    [Fact]
    public async Task DistributeAndFinalizeAsync_WhenTheJobIsRefused_ChangesNoLabel()
    {
        _mockWorkDistributor.Setup(w => w.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(false, null, "no longer in this project", Refused: true));

        var outcome = await _service.DistributeAndFinalizeAsync(TestRequest, CancellationToken.None);

        outcome.Should().Be(new DispatchOutcome(false, false, "no longer in this project") { Refused = true });
        _mockLabelService.VerifyNoOtherCalls();
    }

    // TODO: Add a test that pre-registers a PipelineRun in OrchestratorRunService and asserts it is
    // removed after DistributeAndFinalizeAsync failure. Currently this test only verifies the label
    // swap to agent:next but does not exercise the dangling run-removal branch of RevertFailedDistributionAsync.
    [Fact]
    public async Task DistributeAndFinalizeAsync_WhenDistributeFails_RevertsDistribution()
    {
        _mockWorkDistributor.Setup(w => w.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(false, null, "No agent available"));

        var outcome = await _service.DistributeAndFinalizeAsync(TestRequest, CancellationToken.None);

        outcome.Success.Should().BeFalse();
        outcome.Queued.Should().BeFalse();
        outcome.ErrorMessage.Should().Be("No agent available");

        // Label should be reverted to agent:next
        _mockLabelService.Verify(
            s => s.SwapLabelAsync("ipc-1", "owner/repo#42", AgentLabels.Next,
                LabelTargetKind.Issue, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DistributeAndFinalizeAsync_WhenQueued_KeepsAgentNextAndReturnsQueued()
    {
        // When the distributor returns Queued=true (item enqueued as Pending), the issue is only
        // waiting in the queue — no pod is running. Per the DistributionResult.Queued contract the
        // label MUST stay agent:next; the swap to agent:state:in-progress is deferred until an agent
        // actually picks up the run (AgentHub.RegisterAgent in K8s dispatch mode). The outcome still
        // reports Queued=true so callers know no pod is running yet.
        _mockWorkDistributor.Setup(w => w.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DistributionResult(true, "work-1", null, Queued: true));

        var outcome = await _service.DistributeAndFinalizeAsync(TestRequest, CancellationToken.None);

        outcome.Success.Should().BeTrue();
        outcome.Queued.Should().BeTrue("when enqueued as Pending, outcome must report Queued=true");
        outcome.ErrorMessage.Should().BeNull();

        // Label MUST NOT be swapped to agent:state:in-progress while the item only sits Pending in the queue.
        _mockLabelService.Verify(
            s => s.SwapLabelAsync(It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), AgentLabels.InProgress,
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a queued (Pending) issue must stay agent:next — the in-progress swap is deferred to actual dispatch");
    }

    [Fact]
    public async Task DistributeAndFinalizeAsync_PassesCancellationTokenToDistributor()
    {
        using var cts = new CancellationTokenSource();
        _mockWorkDistributor.Setup(w => w.DistributeAsync(It.IsAny<JobDistributionRequest>(), cts.Token))
            .ReturnsAsync(new DistributionResult(true, "work-1", null));

        await _service.DistributeAndFinalizeAsync(TestRequest, cts.Token);

        _mockWorkDistributor.Verify(
            w => w.DistributeAsync(TestRequest, cts.Token),
            Times.Once);
    }
}

public partial class DispatchOrchestrationServiceTests
{
    // ─── Implementation-run linked issue context ─────────────────────────────

    private static IssueDetail IssueDetailWith(string identifier, string description) => new()
    {
        IsAuthorVerified = true,
        Identifier = identifier,
        Title = $"Issue {identifier}",
        Description = description,
        Labels = []
    };

    private static ImplementationDispatchOrchestrationRequest IssueRunRequest(
        PipelineRunType runType = PipelineRunType.Implementation) => new()
        {
            IssueIdentifier = "42",
            IssueProviderId = "issue-1",
            RepoProviderId = "repo-1",
            BrainProviderId = null,
            PipelineProviderId = null,
            InitiatedBy = "test-user",
            Project = TestProject,
            TaskType = WorkItemTaskType.Implementation,
            RunType = runType
        };

    /// <summary>
    /// Registers a fresh issue provider for the implementation dispatch core (issue "42") and for the
    /// linked-issue fetch: the given <paramref name="parent"/> and each number in
    /// <paramref name="linkedNumbers"/> resolve to an <see cref="IssueDetail"/>. The dispatch core fetches
    /// the issue itself through the same mock, so "42" is always stubbed.
    /// </summary>
    private Mock<IIssueProvider> SetupIssueRunProvider(
        string description, IssueDetail? parent, params string[] linkedNumbers)
    {
        var mock = new Mock<IIssueProvider>();
        mock.Setup(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(IssueDetailWith("42", description));
        mock.Setup(p => p.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<IssueComment>());
        foreach (var number in linkedNumbers)
        {
            mock.Setup(p => p.GetIssueAsync(number, It.IsAny<CancellationToken>()))
                .ReturnsAsync(IssueDetailWith(number, $"Body of {number}"));
        }
        mock.Setup(p => p.GetParentIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(parent);
        _mockProviderFactory
            .Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mock.Object);
        return mock;
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_IssueMentionsOtherIssues_LinkedIssueContextsInOrder()
    {
        SetupStandardMocks();
        SetupIssueRunProvider("See #12, also GH-7 and #12 again", null, "12", "7");
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("12", "7");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_ParentIssue_ComesFirst()
    {
        SetupStandardMocks();
        SetupIssueRunProvider("See #12", IssueDetailWith("3", "Body of 3"), "12");
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("3", "12");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_OutsideParentAndMentionedIssue_ThatNobodyApproved_AreLeftOut()
    {
        static IssueDetail Outside(string id) => new()
        {
            Identifier = id, Title = "T", Description = "Body", Labels = [], Url = "https://github.com/o/r/issues/" + id, IsAuthorVerified = false
        };
        SetupStandardMocks();
        SetupIssueRunProvider("See #12 and #13", Outside("3"), "13")
            .Setup(p => p.GetIssueAsync("12", It.IsAny<CancellationToken>())).ReturnsAsync(Outside("12"));

        var result = await CreateService().PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("13");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_OwnNumberAndParentMentioned_AreSkipped()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider("#42 #3 #12", IssueDetailWith("3", "Body of 3"), "12");
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("3", "12");
        mock.Verify(p => p.GetIssueAsync("3", It.IsAny<CancellationToken>()), Times.Never,
            "the parent is fetched via GetParentIssueAsync, not GetIssueAsync");
        mock.Verify(p => p.GetIssueAsync("42", It.IsAny<CancellationToken>()), Times.Once,
            "only the dispatch core fetches the issue itself; the linked fetch adds no lookup for #42");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_MoreThanFiveCandidates_IncludesAtMostFive()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider(
            "#11 #12 #13 #14 #15 #16", IssueDetailWith("3", "Body of 3"), "11", "12", "13", "14");
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("3", "11", "12", "13", "14");
        mock.Verify(p => p.GetIssueAsync("15", It.IsAny<CancellationToken>()), Times.Never);
        mock.Verify(p => p.GetIssueAsync("16", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_ParentLookupThrows_StillFetchesMentions()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider("#12", null, "12");
        mock.Setup(p => p.GetParentIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("12");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_OneMentionFails_ReturnsTheOthers()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider("#12 #13", null, "13");
        mock.Setup(p => p.GetIssueAsync("12", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts!.Select(c => c.Identifier).Should().Equal("13");
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_NoParentNoMentions_LinkedIssueContextsIsNull()
    {
        SetupStandardMocks();
        SetupIssueRunProvider("No references here", null);
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().BeNull();
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_LinkedIssueCollectionThrows_DispatchStillSucceeds()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider("#12", null, "12");
        _mockProviderFactory
            .SetupSequence(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(mock.Object)
            .Throws(new InvalidOperationException("boom"));
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(IssueRunRequest(), CancellationToken.None);

        result.Should().NotBeNull("linked issues are optional context; a collection failure must not abort dispatch");
        result!.LinkedIssueContexts.Should().BeNull();
    }

    [Fact]
    public async Task PrepareDistributionRequestAsync_NonImplementationRunType_DoesNotFetchLinkedIssues()
    {
        SetupStandardMocks();
        var mock = SetupIssueRunProvider("#12", null);
        var service = CreateService();

        var result = await service.PrepareDistributionRequestAsync(
            IssueRunRequest(PipelineRunType.Review), CancellationToken.None);

        result.Should().NotBeNull();
        result!.LinkedIssueContexts.Should().BeNull();
        mock.Verify(p => p.GetParentIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Rework: the run changes the pull request ─────────────────────────

    private void SetupCiProvider()
    {
        var ciConfig = new ProviderConfig
        {
            Id = "ci-1",
            DisplayName = "CI",
            ProviderType = "github",
            Kind = ProviderKind.Pipeline
        };
        _mockProviderConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync("ci-1", ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciConfig);
        _mockProviderConfigStore
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ciConfig });
    }

    private static ReviewDispatchRequest PullRequestRequest(PipelineRunType runType) => new()
    {
        PrIdentifier = "5",
        PrNumber = 5,
        PrBranchName = "feature/their-branch",
        PrTitle = "Their PR",
        PrUrl = "https://github.com/org/repo/pull/5",
        PrTargetBranch = "main",
        IssueProviderId = "issue-1",
        RepoProviderId = "repo-1",
        InitiatedBy = InitiatedByConstants.LoopRework,
        RunType = runType,
        PipelineProviderId = "ci-1"
    };

    private static JobDistributionRequest ReworkWorkItem() => new()
    {
        IssueIdentifier = "5",
        // Unlike a real rework item, so the assertions show that the repository comes from the task type.
        IssueProviderConfigId = "issue-1",
        RepoProviderConfigId = "repo-1",
        InitiatedBy = InitiatedByConstants.LoopRework,
        TaskType = WorkItemTaskType.Rework,
        RunType = PipelineRunType.Rework,
        AgentSelector = "",
        TimeoutSeconds = 3600
    };

    [Fact]
    public async Task PrepareReviewDistributionRequestAsync_Rework_PreparesAReworkThatPushesAndReadsCi()
    {
        SetupStandardMocks();
        SetupCiProvider();
        var service = CreateService();

        var result = await service.PrepareReviewDistributionRequestAsync(
            PullRequestRequest(PipelineRunType.Rework), TestProject, CancellationToken.None);

        result.Should().NotBeNull();
        result!.TaskType.Should().Be(WorkItemTaskType.Rework);
        result.RunType.Should().Be(PipelineRunType.Rework);
        result.PipelineProviderConfigId.Should().Be("ci-1");
        result.IssueProviderConfigId.Should().Be("repo-1", "a pull request is identified by its repository and number");
        // The run type decides the token scope: only a run that pushes may write.
        _mockTokenVending.Verify(
            t => t.PrepareAgentConfigsAsync(
                It.Is<IReadOnlyList<ProviderConfig>>(configs => configs.Any(c => c.Id == "ci-1")), "repo-1",
                RepositoryTokenScope.Push, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()),
            Times.Once);
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Triage)]
    public async Task PrepareReviewDistributionRequestAsync_RunTypeWithoutAPullRequest_Throws(PipelineRunType runType)
    {
        SetupStandardMocks();
        SetupCiProvider();
        var service = CreateService();

        var act = () => service.PrepareReviewDistributionRequestAsync(
            PullRequestRequest(runType), TestProject, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        _mockTokenVending.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfirmDistributionLabelAsync_Rework_LabelsThePullRequestInTheRepository()
    {
        SetupStandardMocks();
        var service = CreateService();

        await service.ConfirmDistributionLabelAsync(ReworkWorkItem(), CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync("repo-1", "5", AgentLabels.InProgress,
                LabelTargetKind.PullRequest, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RevertFailedDistributionAsync_Rework_PutsAgentReworkBackOnThePullRequest()
    {
        SetupStandardMocks();
        var service = CreateService();

        await service.RevertFailedDistributionAsync(ReworkWorkItem(), CancellationToken.None);

        _mockLabelService.Verify(
            l => l.SwapLabelAsync("repo-1", "5", AgentLabels.Rework,
                LabelTargetKind.PullRequest, It.IsAny<CancellationToken>()),
            Times.Once);
        _mockLabelService.VerifyNoOtherCalls();
    }
}
