using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.UnitTests;

/// <summary>
/// Unit tests for <see cref="ConsolidationJobPreparationService"/>.
/// Directly tests the shared preparation logic used by both SignalR and K8s dispatch paths.
/// </summary>
public sealed class ConsolidationJobPreparationServiceTests
{
    private static readonly string[] E2ELabels = ["e2e"];
    private static readonly string[] KiroDotnetLabels = ["kiro", "dotnet"];
    private static readonly string[] KiroLabels = ["kiro"];

    private readonly Mock<IConfigurationStore> _mockConfigStore = new();
    private readonly Mock<IProjectStore> _mockProjectStore = new();
    private readonly Mock<ITokenVendingService> _mockTokenVending = new();
    private readonly Mock<ILogger> _mockLogger = new();

    public ConsolidationJobPreparationServiceTests()
    {
        // Default: delegate GetProviderConfigByIdAsync to LoadProviderConfigsAsync + filter
        // TODO: Sync-over-async (.GetAwaiter().GetResult()) inside mock Returns lambda is fragile — could deadlock
        // if LoadProviderConfigsAsync is ever set up to return a delayed task. Consider restructuring to avoid blocking call.
        _mockConfigStore
            .Setup(s => s.GetProviderConfigByIdAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .Returns((string id, ProviderKind kind, CancellationToken ct) =>
            {
                var configs = _mockConfigStore.Object.LoadProviderConfigsAsync(kind, ct).GetAwaiter().GetResult();
                return Task.FromResult(configs.FirstOrDefault(c => c.Id == id));
            });

        // Default: return global pipeline config (no overrides)
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        // Default: return empty templates
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>());

        // Default: return empty projects (no owning project found)
        _mockProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject>());

        // Default: token vending returns input configs as-is
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig> configs, string _, RepositoryTokenScope _, CancellationToken _, IReadOnlySet<string>? _) =>
                configs.ToList().AsReadOnly());
    }

    private ConsolidationJobPreparationService CreateService() =>
        new(_mockConfigStore.Object, _mockProjectStore.Object, _mockTokenVending.Object, _mockLogger.Object);

    #region Constructor null guards

    [Fact]
    public void Ctor_Convenience_NullConfigStore_Throws()
    {
        var act = () => new ConsolidationJobPreparationService(
            (IConfigurationStore)null!, _mockProjectStore.Object, _mockTokenVending.Object, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_Convenience_NullProjectStore_Throws()
    {
        var act = () => new ConsolidationJobPreparationService(
            _mockConfigStore.Object, (IProjectStore)null!, _mockTokenVending.Object, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_Convenience_NullTokenVending_Throws()
    {
        var act = () => new ConsolidationJobPreparationService(
            _mockConfigStore.Object, _mockProjectStore.Object, (ITokenVendingService)null!, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_Convenience_NullLogger_Throws()
    {
        var act = () => new ConsolidationJobPreparationService(
            _mockConfigStore.Object, _mockProjectStore.Object, _mockTokenVending.Object, (ILogger)null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Ctor_Primary_ProviderConfigStoreNotIAgentProfileStore_Works()
    {
        // After removing IAgentProfileStore dependency, a plain IProviderConfigStore
        // (that does NOT implement IAgentProfileStore) is now acceptable.
        // The primary constructor only requires IPipelineConfigStore as an optional fallback.
        var plainProviderConfigStore = new Mock<IProviderConfigStore>();
        // Plain IProviderConfigStore that also implements IPipelineConfigStore
        var configStore = new Mock<IConfigurationStore>();
        var act = () => new ConsolidationJobPreparationService(
            configStore.Object, _mockProjectStore.Object, _mockTokenVending.Object, _mockLogger.Object);
        act.Should().NotThrow();
    }

    #endregion

    #region Token scope per run type

    [Fact]
    public async Task PrepareAsync_RefactoringDetection_WhenVendingTokens_ShouldAskForReadAndIssueWriteOnly()
    {
        SetupTemplateWithAllProviders();
        SetupRepoConfigs();
        SetupIssueConfig();
        RepositoryTokenScope? captured = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, _, scope, _, _) => captured = scope)
            .ReturnsAsync(new List<ProviderConfig>());

        await CreateService().PrepareAsync(ConsolidationRunType.RefactoringDetection, "t1", QueuedConnections.None, null, CancellationToken.None);

        // A refactoring scan clones the code repository and creates issues with its token; it never pushes.
        captured.Should().Be(RepositoryTokenScope.ReadAndIssues);
    }

    [Fact]
    public async Task PrepareAsync_BrainConsolidation_WhenVendingTokens_ShouldGiveTheCodeRepositoryAReadToken()
    {
        SetupTemplateWithAllProviders();
        SetupRepoConfigs();
        RepositoryTokenScope? captured = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, _, scope, _, _) => captured = scope)
            .ReturnsAsync(new List<ProviderConfig>());

        await CreateService().PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        // A brain consolidation works on the brain only; the brain's own token is decided per config by the vending service.
        captured.Should().Be(RepositoryTokenScope.Read);
    }

    [Fact]
    public async Task PrepareAsync_NullTemplate_WhenVendingTokens_ShouldAskForReadOnly()
    {
        RepositoryTokenScope? captured = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, _, scope, _, _) => captured = scope)
            .ReturnsAsync(new List<ProviderConfig>());

        await CreateService().PrepareAsync(ConsolidationRunType.BrainConsolidation, null, QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        captured.Should().Be(RepositoryTokenScope.Read);
    }

    #endregion

    #region Issue provider config inclusion

    [Fact]
    public async Task PrepareAsync_RefactoringDetection_IncludesIssueProviderConfig()
    {
        SetupTemplateWithAllProviders();
        SetupRepoConfigs();
        SetupIssueConfig();

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.RefactoringDetection, "t1", QueuedConnections.None, null, CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Any(c => c.Kind == ProviderKind.Issue).Should().BeTrue();
        // TODO: [WARNING] No test verifies that the five repository-settings fields from the template
        // (RequiredLabels, Secrets, SetupSteps, SteeringContent, BlacklistedPaths) are present on
        // the repository ProviderConfig passed to PrepareAgentConfigsAsync. Existing tests only check
        // that a config with the repo's Kind is included, not that RepositorySettings.WithTemplateSettings
        // was called or that any template field appears in the result. A regression removing the
        // WithTemplateSettings call in ConsolidationJobPreparationService would not be detected.
        // Add a test asserting a template-sourced field (e.g. RequiredLabels) on the captured repo config
        // (TestQualityReviewer finding — "Consolidation: a refactoring scan's repository config carries the template's fields").
    }

    [Fact]
    public async Task PrepareAsync_NonRefactoring_ExcludesIssueProviderConfig()
    {
        SetupTemplateWithAllProviders();
        SetupRepoConfigs();
        SetupIssueConfig();

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, null, CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Any(c => c.Kind == ProviderKind.Issue).Should().BeFalse();
    }

    #endregion

    #region Template resolution — partial configs

    [Fact]
    public async Task PrepareAsync_TemplateWithRepoOnly_NoBrain_NoIssue()
    {

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Repo Only",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig });

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Select(c => c.Id).Should().Equal(["agent-cfg"], "a brain consolidation gets no connection to the repository");
    }

    [Fact]
    public async Task PrepareAsync_BrainConsolidation_GetsTheBrainWithoutTheRepository()
    {

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Full",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1",
            BrainProviderId = "bp-1"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        var brainConfig = new ProviderConfig { Id = "bp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Brain" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig, brainConfig });

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Select(c => c.Id).Should().Equal(["agent-cfg", "bp-1"], "a brain consolidation gets no connection to the repository");
    }

    [Fact]
    public async Task PrepareAsync_NullTemplateId_OnlyAgentConfig()
    {

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        var result = await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, null, QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Should().HaveCount(1);
        capturedConfigs[0].Kind.Should().Be(ProviderKind.Agent);
        result.RepoProviderConfigId.Should().BeEmpty();
    }

    [Fact]
    public async Task PrepareAsync_TemplateNotFound_OnlyAgentConfig()
    {

        // Template "nonexistent" is not in the list
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "other", Name = "Other", IssueProviderId = "ip", RepoProviderId = "rp" }
            });

        IReadOnlyList<ProviderConfig>? capturedConfigs = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => capturedConfigs = configs)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "nonexistent", QueuedConnections.None, AgentConfig("agent-cfg"), CancellationToken.None);

        capturedConfigs.Should().NotBeNull();
        capturedConfigs!.Should().HaveCount(1);
        capturedConfigs[0].Kind.Should().Be(ProviderKind.Agent);
    }

    #endregion

    #region Token vending correctness

    [Fact]
    public async Task PrepareAsync_TokenVendingCalledWithCorrectRepoId()
    {

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Test",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig });

        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        string? capturedRepoId = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, repoId, _, _, _) => capturedRepoId = repoId)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.RefactoringDetection, "t1", QueuedConnections.None, null, CancellationToken.None);

        capturedRepoId.Should().Be("rp-1");
    }

    [Fact]
    public async Task PrepareAsync_NoAgentConfigs_NullTemplate_SkipsTokenVending()
    {
        // No agent configs
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        var result = await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, null, QueuedConnections.None, null, CancellationToken.None);

        _mockTokenVending.Verify(
            t => t.PrepareAgentConfigsAsync(It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()),
            Times.Never);
        result.ProviderConfigs.Should().BeEmpty();
    }

    #endregion

    #region Cross-mode parity

    // PrepareAsync_SameInputs_ProducesSameResult_RegardlessOfCallerContext was removed.
    // It was self-documented as tautological: called the same method twice with identical
    // inputs and deterministic mocks, verifying only internal consistency rather than
    // correctness against an independent specification.

    #endregion

    #region Pipeline configuration resolution

    [Fact]
    public async Task WhenGlobalConfigHasRefactoringReviewEnabledTrue_AndProjectOverrideSetsItFalse_PrepareAsync_ReturnsResolvedConfigWithRefactoringReviewEnabledFalse()
    {
        // Arrange: global config has RefactoringReviewEnabled = true (the default)
        // TODO [WARNING]: This test is structurally an integration test of PipelineConfigurationResolver.ApplyProjectOverrides
        // through the service. Its correctness depends on PipelineProject.RefactoringReviewEnabled being the exact field
        // that ApplyProjectOverrides reads. If the property were renamed or mapped differently, the assertion BeFalse()
        // would correctly catch that (the resolver would silently not apply the override and the result would remain true).
        // Consider adding a comment or guard assertion confirming the resolver was invoked with the project object to make
        // the intent explicit (e.g., verify _mockProjectStore.LoadProjectsAsync was called, or document the field mapping).
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        var templateId = "t1";
        var project = new PipelineProject
        {
            Id = "proj-1",
            Name = "Test Project",
            TemplateIds = [templateId],
            RefactoringReviewEnabled = false   // project override: disable review
        };

        _mockProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject> { project });

        var template = new PipelineJobTemplate
        {
            Id = templateId,
            Name = "Test Template",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var repoConfig = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo"
        };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig });

        var svc = CreateService();

        // Act
        var result = await svc.PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId,
            QueuedConnections.None,
            null,
            CancellationToken.None);

        // Assert: project override must have been applied
        result.PipelineConfiguration.Should().NotBeNull();
        result.PipelineConfiguration!.RefactoringReviewEnabled.Should().BeFalse(
            "project override sets RefactoringReviewEnabled = false and must be applied via PipelineConfigurationResolver.ResolveAsync");
    }

    [Fact]
    public async Task WhenProjectHasAgentTimeoutOverride_PrepareAsync_ReturnsConfigWithOverriddenAgentTimeout()
    {
        var expectedTimeout = TimeSpan.FromMinutes(90);

        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        var templateId = "t2";
        var project = new PipelineProject
        {
            Id = "proj-2",
            Name = "Timeout Project",
            TemplateIds = [templateId],
            AgentTimeout = expectedTimeout
        };

        _mockProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject> { project });

        var template = new PipelineJobTemplate
        {
            Id = templateId,
            Name = "Timeout Template",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-2"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var repoConfig = new ProviderConfig
        {
            Id = "rp-2",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo"
        };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig });

        var svc = CreateService();

        var result = await svc.PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId,
            QueuedConnections.None,
            null,
            CancellationToken.None);

        result.PipelineConfiguration.Should().NotBeNull();
        result.PipelineConfiguration!.AgentTimeout.Should().Be(expectedTimeout,
            "project override sets AgentTimeout and must be applied via PipelineConfigurationResolver.ResolveAsync");
    }

    [Fact]
    public async Task WhenTemplateHasNoRepoProvider_PrepareAsync_StillAppliesProjectOverrides()
    {
        // Regression: a template with no RepoProviderId still belongs to a project whose overrides
        // (e.g. AgentTimeout) must be applied. Template-level overrides need a repoProviderId, but
        // project overrides do not — the empty-repo path applies them via ApplyProjectOverrides
        // instead of falling back to the raw global config.
        var expectedTimeout = TimeSpan.FromMinutes(77);

        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());

        var templateId = "t-no-repo";
        var project = new PipelineProject
        {
            Id = "proj-no-repo",
            Name = "No-Repo Project",
            TemplateIds = [templateId],
            AgentTimeout = expectedTimeout
        };
        _mockProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject> { project });

        var template = new PipelineJobTemplate
        {
            Id = templateId,
            Name = "No-Repo Template",
            IssueProviderId = "ip-1",
            RepoProviderId = "" // no repo provider configured
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });

        var svc = CreateService();

        var result = await svc.PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId,
            QueuedConnections.None,
            null,
            CancellationToken.None);

        result.PipelineConfiguration.AgentTimeout.Should().Be(expectedTimeout,
            "project overrides must apply even when the template has no RepoProviderId");
    }

    [Fact]
    public async Task WhenTemplateIdIsNull_PrepareAsync_PipelineConfigurationReflectsGlobalConfig()
    {
        // When no templateId is provided, PrepareAsync falls back to the global config load
        // without project or template overrides.

        // TODO [WARNING]: The assertion below is tautological. new PipelineConfiguration() has
        // RefactoringReviewEnabled = true by default, which is also what the mock returns. If PrepareAsync
        // were changed to return new PipelineConfiguration() directly without calling LoadPipelineConfigAsync,
        // this assertion would still pass. To make this test meaningful, set the mock to return a config with
        // a non-default value (e.g., RefactoringReviewEnabled = false) and assert the result reflects that
        // value, or verify that LoadPipelineConfigAsync was called at least once (Times.AtLeastOnce()).
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());


        var svc = CreateService();

        var result = await svc.PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            null,
            QueuedConnections.None,
            AgentConfig("agent-cfg"),
            CancellationToken.None);

        result.PipelineConfiguration.Should().NotBeNull();
        // Global default: RefactoringReviewEnabled = true (no project to override it)
        result.PipelineConfiguration!.RefactoringReviewEnabled.Should().BeTrue();
    }

    #endregion

    // ── PrepareAsync — no template, no agent config ───────────────────

    [Fact]
    public async Task PrepareAsync_NoTemplateNoAgentConfig_ReturnsEmptyConfigs()
    {
        SetupEmptyProviders();

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: null,
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        result.ProviderConfigs.Should().BeEmpty();
        result.RepoProviderConfigId.Should().BeEmpty();
    }

    [Fact]
    public async Task PrepareAsync_NullAgentConfig_DoesNotThrow()
    {
        // No agent config: none is injected and the call succeeds.
        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation, null, QueuedConnections.None, null, CancellationToken.None);
        result.Should().NotBeNull();
        result.ProviderConfigs.Should().BeEmpty();
    }

    // ── PrepareAsync — with an agent config, no template ──────────────────

    [Fact]
    public async Task PrepareAsync_AgentConfig_IsInjectedAsGiven()
    {
        // Spec 053 DD5: the enricher builds the config from the profile and its route; no kind-Agent config is loaded.
        var agentConfig = AgentConfig("kiro-profile");
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
            It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(), It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig> configs, string _, RepositoryTokenScope _, CancellationToken _, IReadOnlySet<string>? _) => configs);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: null,
            queued: QueuedConnections.None,
            agentConfig: agentConfig,
            ct: CancellationToken.None);

        result.ProviderConfigs.Should().ContainSingle().Which.Should().BeSameAs(agentConfig);
        _mockConfigStore.Verify(
            s => s.LoadProviderConfigsAsync(ProviderKind.Agent, It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── PrepareAsync — with template ──────────────────────────────────────

    [Fact]
    public async Task PrepareAsync_WithTemplate_ResolvesRepoProvider()
    {
        SetupEmptyProviders();
        var repoConfig = MakeConfig("repo", ProviderKind.Repository);
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig } as IReadOnlyList<ProviderConfig>);

        var template = MakeTemplate("t1");
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template } as IReadOnlyList<PipelineJobTemplate>);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: new TemplateId("t1"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        result.RepoProviderConfigId.Should().Be("repo");
    }

    [Fact]
    public async Task PrepareAsync_RefactoringType_AddsIssueProvider()
    {
        SetupEmptyProviders();
        var repoConfig = MakeConfig("repo", ProviderKind.Repository);
        var issueConfig = MakeConfig("github", ProviderKind.Issue);
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig } as IReadOnlyList<ProviderConfig>);
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync("github", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var template = MakeTemplate("t1");
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template } as IReadOnlyList<PipelineJobTemplate>);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.RefactoringDetection,
            templateId: new TemplateId("t1"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        // repo + issue = 2 configs
        result.ProviderConfigs.Should().HaveCount(2);
    }

    [Fact]
    public async Task PrepareAsync_TemplateNotFound_ReturnsEmptyProviderConfig()
    {
        SetupEmptyProviders();
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>() as IReadOnlyList<PipelineJobTemplate>);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: new TemplateId("missing"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        result.RepoProviderConfigId.Should().BeEmpty();
    }

    // ── BrainProviderConfigId propagation ────────────────────────────────

    [Fact]
    public async Task PrepareAsync_WithTemplateThatHasBrainProvider_PopulatesBrainProviderConfigId()
    {
        // Arrange: template has both RepoProviderId and BrainProviderId; brain config is in the store
        SetupEmptyProviders();
        var repoConfig = MakeConfig("repo", ProviderKind.Repository);
        // TODO: [WARNING] brainConfig is created with ProviderKind.Repository instead of the correct
        // brain provider kind. BrainProviderConfigId is resolved from template.BrainProviderId before
        // the store lookup, so the test passes regardless of kind. However, using the wrong kind
        // reduces test fidelity: if ResolveTemplateProviderConfigsAsync ever filters on provider kind
        // when appending brain configs to rawConfigs, this test would silently stop exercising the
        // intended store-lookup path while still returning the correct ID.
        // Fix: use the appropriate ProviderKind for brain providers (e.g. ProviderKind.Brain or equivalent).
        var brainConfig = MakeConfig("brain-1", ProviderKind.Repository);
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig, brainConfig } as IReadOnlyList<ProviderConfig>);

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "T",
            IssueProviderId = "github",
            RepoProviderId = "repo",
            BrainProviderId = "brain-1",
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template } as IReadOnlyList<PipelineJobTemplate>);

        // Act
        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: new TemplateId("t1"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        // Assert: BrainProviderConfigId is forwarded from the template
        result.BrainProviderConfigId.Should().Be("brain-1",
            "PrepareAsync must populate BrainProviderConfigId from the template's BrainProviderId");
    }

    [Fact]
    public async Task PrepareAsync_WithTemplateThatHasBrainProvider_BrainConfigNotInStore_StillPopulatesBrainProviderConfigId()
    {
        // Arrange: template has BrainProviderId but the brain ProviderConfig is absent from the store.
        // brainProviderId is assigned from template.BrainProviderId BEFORE the store lookup, so the
        // ID is still present even when the config object is missing.
        SetupEmptyProviders();
        var repoConfig = MakeConfig("repo", ProviderKind.Repository);
        // Store only has the repo config — brain config is intentionally absent
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig } as IReadOnlyList<ProviderConfig>);

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "T",
            IssueProviderId = "github",
            RepoProviderId = "repo",
            BrainProviderId = "brain-missing",
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template } as IReadOnlyList<PipelineJobTemplate>);

        // Act
        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: new TemplateId("t1"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        // Assert: ID is still set even though the ProviderConfig object was not found in the store
        result.BrainProviderConfigId.Should().Be("brain-missing",
            "BrainProviderConfigId is resolved from the template field, not from the store lookup; " +
            "the store lookup only gates whether the ProviderConfig object is appended to rawConfigs");
    }

    [Fact]
    public async Task PrepareAsync_WithTemplateThatHasNoBrainProvider_BrainProviderConfigIdIsNull()
    {
        // Arrange: template has no BrainProviderId
        SetupEmptyProviders();
        var repoConfig = MakeConfig("repo", ProviderKind.Repository);
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig } as IReadOnlyList<ProviderConfig>);

        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "T",
            IssueProviderId = "github",
            RepoProviderId = "repo",
            // BrainProviderId intentionally not set (null/empty)
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template } as IReadOnlyList<PipelineJobTemplate>);

        // Act
        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: new TemplateId("t1"),
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        // TODO: [WARNING] This assertion is tautological: when BrainProviderId is not set on the template,
        // brainProviderId stays null and BrainProviderConfigId defaults to null on the record even if the
        // `BrainProviderConfigId = brainProviderId` assignment were removed from PrepareAsync. The test
        // cannot distinguish "correctly set to null" from "never set (property default)". To make it a
        // true regression guard, consider initialising ConsolidationJobPreparationResult with a non-null
        // sentinel for BrainProviderConfigId and asserting it is overwritten to null, or pair it with a
        // mutation-style assertion that verifies the field is explicitly assigned.
        // Assert
        result.BrainProviderConfigId.Should().BeNull(
            "BrainProviderConfigId must be null when the template has no BrainProviderId configured");
    }

    [Fact]
    public async Task PrepareAsync_WithNullTemplate_BrainProviderConfigIdIsNull()
    {
        // Arrange: global consolidation run — no template
        SetupEmptyProviders();

        // Act
        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation,
            templateId: null,
            queued: QueuedConnections.None,
            agentConfig: null,
            ct: CancellationToken.None);

        // TODO: [WARNING] This assertion is tautological: when templateId is null, PrepareAsync never
        // enters the template-resolution branch so brainProviderId stays null. BrainProviderConfigId
        // defaults to null on ConsolidationJobPreparationResult even if the `BrainProviderConfigId =
        // brainProviderId` line were removed. The test would pass for the wrong reason. To provide
        // meaningful regression protection for the null-template path specifically, either rely solely
        // on the positive test (with-template case) or use a test double that validates the exact
        // return-value assignment rather than the null default.
        // Assert: global runs must not have a brain provider config ID
        result.BrainProviderConfigId.Should().BeNull(
            "BrainProviderConfigId must be null for global consolidation runs with no template");
    }

    #region Helpers

    private void SetupTemplateWithAllProviders()
    {
        var template = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Full Template",
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1",
            BrainProviderId = "bp-1"
        };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });
    }

    private void SetupRepoConfigs()
    {
        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        var brainConfig = new ProviderConfig { Id = "bp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Brain" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig, brainConfig });
    }

    private void SetupIssueConfig()
    {
        var issueConfig = new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "Issue" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { issueConfig });
    }

    #endregion

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static ProviderConfig MakeConfig(string id, ProviderKind kind) =>
        new() { Id = id, Kind = kind, DisplayName = "T", ProviderType = "GitHub" };

    private static PipelineJobTemplate MakeTemplate(string id = "t1") =>
        new() { Id = id, Name = "T", IssueProviderId = "github", RepoProviderId = "repo" };

    private void SetupEmptyProviders()
    {
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ProviderConfig>() as IReadOnlyList<ProviderConfig>);
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
            It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(), It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig> configs, string _, RepositoryTokenScope _, CancellationToken _, IReadOnlySet<string>? _) => configs);
    }

    #region BrainReadOnly token narrowing

    /// <summary>
    /// When BrainReadOnly is true in the resolved pipeline config, the brain provider config ID
    /// must be passed in readOnlyConfigIds to PrepareAgentConfigsAsync.
    /// </summary>
    [Fact]
    public async Task PrepareAsync_BrainReadOnly_True_PassesBrainIdInReadOnlyConfigIds()
    {
        // Arrange: a template with a brain provider; global config has BrainReadOnly = true
        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        var brainConfig = new ProviderConfig { Id = "brain-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Brain" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig, brainConfig });

        var template = new PipelineJobTemplate { Id = "t1", Name = "T", IssueProviderId = "ip-1", RepoProviderId = "rp-1", BrainProviderId = "brain-1" };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });


        // Global config: BrainReadOnly = true
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { BrainReadOnly = true });

        IReadOnlySet<string>? capturedReadOnlyIds = null;
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, _, _, _, readOnlyIds) => capturedReadOnlyIds = readOnlyIds)
            .ReturnsAsync(new List<ProviderConfig>());

        // Act
        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, AgentConfig("agent-1"), CancellationToken.None);

        // Assert: brain config ID must be in readOnlyConfigIds
        capturedReadOnlyIds.Should().NotBeNull("readOnlyConfigIds must be set when BrainReadOnly is true");
        capturedReadOnlyIds!.Should().Contain("brain-1",
            "brain provider config ID must be in readOnlyConfigIds when BrainReadOnly is true");
    }

    /// <summary>
    /// When BrainReadOnly is false, readOnlyConfigIds must be null (no narrowing).
    /// </summary>
    [Fact]
    public async Task PrepareAsync_BrainReadOnly_False_PassesNullReadOnlyConfigIds()
    {
        var repoConfig = new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Repo" };
        var brainConfig = new ProviderConfig { Id = "brain-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Brain" };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { repoConfig, brainConfig });

        var template = new PipelineJobTemplate { Id = "t1", Name = "T", IssueProviderId = "ip-1", RepoProviderId = "rp-1", BrainProviderId = "brain-1" };
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template });


        // Global config: BrainReadOnly = false (default)
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { BrainReadOnly = false });

        IReadOnlySet<string>? capturedReadOnlyIds = new HashSet<string> { "sentinel" }; // start non-null
        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(),
                It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (_, _, _, _, readOnlyIds) => capturedReadOnlyIds = readOnlyIds)
            .ReturnsAsync(new List<ProviderConfig>());

        var svc = CreateService();
        await svc.PrepareAsync(ConsolidationRunType.BrainConsolidation, "t1", QueuedConnections.None, AgentConfig("agent-1"), CancellationToken.None);

        capturedReadOnlyIds.Should().BeNull(
            "readOnlyConfigIds must be null when BrainReadOnly is false (no token narrowing)");
    }

    // TODO [WARNING]: missing test for project-level BrainReadOnly override in ConsolidationJobPreparationService.
    // The two new tests cover only the global-setting source for BrainReadOnly. The service calls
    // the full ResolvePipelineConfigurationAsync which applies project overrides, but no test verifies
    // that a PipelineProject with BrainReadOnly = true causes the brain config ID to be passed in
    // readOnlyConfigIds. A regression in ApplyProjectOverrides for BrainReadOnly would not be caught
    // (issue #3573, TestQualityReviewer finding).

    #endregion

    // ── Agent config factory ──────────────────────────────────────────────

    /// <summary>The agent config the enricher builds from the routed profile and its route (spec 053 DD5).</summary>
    private static ProviderConfig AgentConfig(string id) =>
        new() { Id = id, Kind = ProviderKind.Agent, ProviderType = "KiroCli", DisplayName = "Agent" };

    #region Which brain a review works on (spec 062 DD8)

    private static ProviderConfig Repository(string id, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = id, Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = id, RepositoryRole = role
    };

    private void Stored(params ProviderConfig[] repositories) =>
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>())).ReturnsAsync(repositories);

    /// <summary>
    /// The first repository on a shared brain lends the review its ID, not its connection: vending its token would fail the
    /// review of every team's brain when that team's key is broken.
    /// </summary>
    [Fact]
    public async Task ASharedBrainsReview_GetsTheBrainOnly_AndKeepsTheQueuedRepositoryId()
    {
        Stored(Repository("rp-1"), Repository("brain", RepositoryRole.Brain));

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation, null, new QueuedConnections("rp-1", "brain"), AgentConfig("agent-cfg"), CancellationToken.None);

        result.ProviderConfigs.Select(c => c.Id).Should().Equal("agent-cfg", "brain");
        result.RepoProviderConfigId.Should().Be("rp-1");
        result.BrainProviderConfigId.Should().Be("brain");
    }

    [Fact]
    public async Task ABrainSwitchedWhileTheReviewWaits_IsNotReviewed_TheQueuedOneIs()
    {
        Stored(Repository("rp-1"), Repository("own-brain", RepositoryRole.Brain), Repository("shared-brain", RepositoryRole.Brain));
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new PipelineJobTemplate { Id = "t1", Name = "Api", RepoProviderId = "rp-1", IssueProviderId = "ip-1", BrainProviderId = "shared-brain" }]);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation, "t1", new QueuedConnections("rp-1", "own-brain"), null, CancellationToken.None);

        result.BrainProviderConfigId.Should().Be("own-brain");
        result.ProviderConfigs.Select(c => c.Id).Should().Equal("own-brain");
    }

    /// <summary>The review does not block a move of the repository, so by the claim it can be another team's.</summary>
    [Fact]
    public async Task TheReviewOfAProjectsBrain_NeverGetsTheRepository_NorAsksForItsToken()
    {
        Stored(Repository("rp-1"), Repository("own-brain", RepositoryRole.Brain));
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new PipelineJobTemplate { Id = "t1", Name = "Api", RepoProviderId = "rp-1", IssueProviderId = "ip-1", BrainProviderId = "own-brain" }]);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.BrainConsolidation, "t1", new QueuedConnections("rp-1", "own-brain"), AgentConfig("agent-cfg"), CancellationToken.None);

        result.RepoProviderConfigId.Should().Be("rp-1", "the token refresh refuses an empty ID");
        _mockTokenVending.Verify(t => t.PrepareAgentConfigsAsync(
            It.Is<IReadOnlyList<ProviderConfig>>(configs => configs.Select(c => c.Id).SequenceEqual(new[] { "agent-cfg", "own-brain" })),
            "rp-1", RepositoryTokenScope.Read, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()), Times.Once);
    }

    [Fact]
    public async Task ARefactoringScan_StillUsesTheBrainOfItsTemplate()
    {
        Stored(Repository("rp-1"), Repository("old-brain", RepositoryRole.Brain), Repository("new-brain", RepositoryRole.Brain));
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            [new PipelineJobTemplate { Id = "t1", Name = "Api", RepoProviderId = "rp-1", IssueProviderId = "ip-1", BrainProviderId = "new-brain" }]);

        var result = await CreateService().PrepareAsync(
            ConsolidationRunType.RefactoringDetection, "t1", new QueuedConnections("rp-1", "old-brain"), null, CancellationToken.None);

        result.BrainProviderConfigId.Should().Be("new-brain");
    }

    #endregion
}
