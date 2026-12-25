using AwesomeAssertions;
using Moq;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Web.UnitTests.Dispatch;

/// <summary>
/// Unit tests for provider config building and token vending logic
/// on <see cref="DispatchInfrastructure"/>.
/// </summary>
public class ProviderConfigBuilderTests
{
    private readonly Mock<IConfigurationStore> _mockConfigStore = new();
    private readonly Mock<ITokenVendingService> _mockTokenVending = new();
    private readonly Mock<IProviderFactory> _mockProviderFactory = new();
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly ILogger _logger = new Mock<ILogger>().Object;
    private readonly DispatchInfrastructure _infra;

    private const string RepoProviderId = "repo-1";
    private const string IssueProviderId = "issue-1";
    private const string AgentProviderId = "agent-1";
    private const string BrainProviderId = "brain-1";
    private const string PipelineProviderId = "pipeline-1";

    /// <summary>The agent config the enricher builds from the routed profile and route (spec 053 DD5).</summary>
    private static readonly ProviderConfig AgentConfig = CreateConfig(AgentProviderId, ProviderKind.Agent);

    public ProviderConfigBuilderTests()
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(),
            new ReviewerResolver(),
            _mockConfigStore.Object);

        _infra = new DispatchInfrastructure(
            _mockTokenVending.Object,
            _mockProviderFactory.Object,
            _mockLabelService.Object,
            resolution);
    }

    private static ProviderConfig CreateConfig(string id, ProviderKind kind) => new()
    {
        Id = id,
        Kind = kind,
        ProviderType = "test",
        DisplayName = id,
        Settings = new Dictionary<string, string>()
    };

    private void SetupConfigStore()
    {
        var repoConfig = CreateConfig(RepoProviderId, ProviderKind.Repository);
        var brainConfig = CreateConfig(BrainProviderId, ProviderKind.Repository);
        var pipelineConfig = CreateConfig(PipelineProviderId, ProviderKind.Pipeline);

        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { repoConfig, brainConfig });
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { pipelineConfig });

        // Default: no templates (no enrichment). Override per test when template enrichment is needed.
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());
    }

    // ── BuildAgentProviderConfigsAsync ──

    [Fact]
    public async Task BuildAsync_WithRepoAndAgent_ReturnsBothConfigs()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, null, _logger, CancellationToken.None);

        result.Should().HaveCount(2);
        result[0].Id.Should().Be(RepoProviderId);
        result[1].Id.Should().Be(AgentProviderId);
    }

    [Fact]
    public async Task BuildAsync_AddsTheGivenAgentConfig_WithoutLoadingAgentProviderConfigs()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, null, _logger, CancellationToken.None);

        result[1].Should().BeSameAs(AgentConfig);
        _mockConfigStore.Verify(
            s => s.LoadProviderConfigsAsync(ProviderKind.Agent, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task BuildAsync_WithoutAgentConfig_ReturnsTheOtherConfigsOnly()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, null, null, PipelineProviderId, _logger, CancellationToken.None);

        result.Select(c => c.Id).Should().Equal(RepoProviderId, PipelineProviderId);
    }

    [Fact]
    public async Task BuildAsync_WithBrainProvider_IncludesBrainConfig()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, BrainProviderId, null, _logger, CancellationToken.None);

        result.Should().HaveCount(3);
        result.Should().Contain(c => c.Id == BrainProviderId);
    }

    [Fact]
    public async Task BuildAsync_WithPipelineProvider_IncludesPipelineConfig()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, PipelineProviderId, _logger, CancellationToken.None);

        result.Should().HaveCount(3);
        result.Should().Contain(c => c.Id == PipelineProviderId);
    }

    [Fact]
    public async Task BuildAsync_WithAllProviders_ReturnsAllFourConfigs()
    {
        SetupConfigStore();

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, BrainProviderId, PipelineProviderId, _logger, CancellationToken.None);

        result.Should().HaveCount(4);
        result[0].Id.Should().Be(RepoProviderId);
        result[1].Id.Should().Be(AgentProviderId);
        result[2].Id.Should().Be(BrainProviderId);
        result[3].Id.Should().Be(PipelineProviderId);
    }

    // ── PrepareDispatchCoreAsync — tokens, and a project's other repositories as clone-only ──

    /// <summary>What token vending returned for the job's configs and for the clone-only configs.</summary>
    private readonly List<ProviderConfig> _vendedJobConfigs = [];
    private readonly List<ProviderConfig> _vendedCloneConfigs = [];

    /// <summary>The read-only ids of each call that vended the job's configs.</summary>
    private readonly List<IReadOnlySet<string>?> _readOnlyIdsPerCall = [];

    /// <summary>
    /// Token vending that returns a new instance per config, as the real service does, so vended and raw configs can
    /// be told apart. Records what was prepared how.
    /// </summary>
    private (List<ProviderConfig> JobConfigs, List<ProviderConfig> CloneConfigs) CapturePreparedConfigs()
    {
        var jobConfigs = new List<ProviderConfig>();
        var cloneConfigs = new List<ProviderConfig>();
        _mockTokenVending
            .Setup(t => t.PrepareAgentConfigsAsync(It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<string>(), It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig> configs, string _, RepositoryTokenScope _, CancellationToken _, IReadOnlySet<string>? readOnlyIds) =>
            {
                jobConfigs.AddRange(configs);
                _readOnlyIdsPerCall.Add(readOnlyIds);
                var vended = CopyOf(configs);
                _vendedJobConfigs.AddRange(vended);
                return vended;
            });
        _mockTokenVending
            .Setup(t => t.PrepareReadOnlyCloneConfigsAsync(It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig> configs, CancellationToken _) =>
            {
                cloneConfigs.AddRange(configs);
                var vended = CopyOf(configs);
                _vendedCloneConfigs.AddRange(vended);
                return vended;
            });
        return (jobConfigs, cloneConfigs);
    }

    private static IReadOnlyList<ProviderConfig> CopyOf(IReadOnlyList<ProviderConfig> configs) =>
        configs.Select(c => CreateConfig(c.Id, c.Kind)).ToList();

    /// <summary>
    /// A dispatch about a pull request (a review's subject), so no tracker is read. The pipeline configuration is the
    /// default, apart from the global and the project's brain read-only settings.
    /// </summary>
    private DispatchCoreRequest CoreRequest(
        string? brainProviderId = null,
        IReadOnlyList<string>? additionalRepoProviderIds = null,
        RepositoryTokenScope repoTokenScope = RepositoryTokenScope.Push,
        bool globalBrainReadOnly = false,
        bool? projectBrainReadOnly = null)
    {
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { BrainReadOnly = globalBrainReadOnly });
        return new DispatchCoreRequest(
            StackLabels: null,
            IssueIdentifier: new IssueIdentifier("5"),
            IssueProviderId: new ProviderConfigId(IssueProviderId),
            RepoProviderId: new ProviderConfigId(RepoProviderId),
            AgentConfig: AgentConfig,
            BrainProviderId: brainProviderId,
            PipelineProviderId: null,
            Project: new PipelineProject { Id = "project-1", Name = "Project", BrainReadOnly = projectBrainReadOnly },
            Logger: _logger,
            RepoTokenScope: repoTokenScope,
            AdditionalRepoProviderIds: additionalRepoProviderIds,
            PullRequest: new IssueDetail { Identifier = "5", Title = "Add pagination", Description = "", Labels = [], IsAuthorVerified = true });
    }

    [Fact]
    public async Task PrepareDispatchCoreAsync_WithAdditionalRepoProviderIds_PreparesThemAsCloneOnlyConfigs()
    {
        var additionalRepoConfig = CreateConfig("repo-2", ProviderKind.Repository);
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { CreateConfig(RepoProviderId, ProviderKind.Repository), additionalRepoConfig });
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());
        var (jobConfigs, cloneConfigs) = CapturePreparedConfigs();

        var result = await _infra.PrepareDispatchCoreAsync(CoreRequest(additionalRepoProviderIds: ["repo-2"]), CancellationToken.None);

        jobConfigs.Select(c => c.Id).Should().Equal(RepoProviderId, AgentProviderId);
        cloneConfigs.Select(c => c.Id).Should().Equal("repo-2");
        result!.Value.ProviderConfigs.Select(c => c.Id).Should().Equal(RepoProviderId, AgentProviderId, "repo-2");
        result.Value.ProviderConfigs.Should().Equal([.. _vendedJobConfigs, .. _vendedCloneConfigs],
            "the agent gets what token vending returned, never the raw configs with their private keys");
    }

    [Fact]
    public async Task PrepareDispatchCoreAsync_AdditionalIds_SkipThePrimaryRepoTheBrainDuplicatesAndEmptyIds()
    {
        SetupConfigStore();
        var (_, cloneConfigs) = CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(
            CoreRequest(BrainProviderId, additionalRepoProviderIds: [RepoProviderId, BrainProviderId, null!, "", RepoProviderId]),
            CancellationToken.None);

        cloneConfigs.Should().BeEmpty("the job's own repository and brain already have job configs");
    }

    [Fact]
    public async Task PrepareDispatchCoreAsync_AdditionalIds_PrepareEachOtherRepositoryOnce_AndNeverLookUpAnEmptyId()
    {
        SetupConfigStore();
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                CreateConfig(RepoProviderId, ProviderKind.Repository),
                CreateConfig("repo-2", ProviderKind.Repository),
                CreateConfig("repo-3", ProviderKind.Repository)
            });
        var (_, cloneConfigs) = CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(
            CoreRequest(additionalRepoProviderIds: ["repo-2", "", "repo-2", null!, RepoProviderId, "repo-3"]),
            CancellationToken.None);

        cloneConfigs.Select(c => c.Id).Should().Equal("repo-2", "repo-3");
        _mockConfigStore.Verify(s => s.GetProviderConfigByIdAsync(
            It.IsAny<string>(), ProviderKind.Repository, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, null, false)]  // the global setting
    [InlineData(false, true, false)] // the project's own setting, over the global one
    [InlineData(false, null, true)]  // the repository template's switch
    public async Task PrepareDispatchCoreAsync_WithAReadOnlyBrain_ShouldPassOnlyTheBrainAsReadOnly(
        bool globalReadOnly, bool? projectReadOnly, bool templateReadOnly)
    {
        SetupConfigStore();
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PipelineJobTemplate
            {
                Id = "template-1",
                Name = "T",
                IssueProviderId = IssueProviderId,
                RepoProviderId = RepoProviderId,
                BrainReadOnly = templateReadOnly
            }]);
        CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(
            CoreRequest(BrainProviderId, globalBrainReadOnly: globalReadOnly, projectBrainReadOnly: projectReadOnly),
            CancellationToken.None);

        _vendedJobConfigs.Select(c => c.Id).Should().Equal(RepoProviderId, AgentProviderId, BrainProviderId);
        _readOnlyIdsPerCall.Should().ContainSingle().Which.Should().Equal(BrainProviderId);
    }

    [Theory]
    [InlineData(false, null)] // neither setting
    [InlineData(true, false)] // the project's own setting, over the global one
    public async Task PrepareDispatchCoreAsync_WithAWritableBrain_ShouldPassNoReadOnlyIds(
        bool globalReadOnly, bool? projectReadOnly)
    {
        SetupConfigStore();
        CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(
            CoreRequest(BrainProviderId, globalBrainReadOnly: globalReadOnly, projectBrainReadOnly: projectReadOnly),
            CancellationToken.None);

        _vendedJobConfigs.Select(c => c.Id).Should().Equal(RepoProviderId, AgentProviderId, BrainProviderId);
        _readOnlyIdsPerCall.Should().ContainSingle().Which.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PrepareDispatchCoreAsync_WithAReadOnlySettingButNoBrain_ShouldPassNoReadOnlyIds(string? brainProviderId)
    {
        SetupConfigStore();
        CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(
            CoreRequest(brainProviderId, globalBrainReadOnly: true), CancellationToken.None);

        _readOnlyIdsPerCall.Should().ContainSingle().Which.Should().BeNull();
    }

    [Fact]
    public async Task PrepareDispatchCoreAsync_WithoutAdditionalRepoProviderIds_PreparesNoCloneConfigs()
    {
        SetupConfigStore();
        CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(CoreRequest(), CancellationToken.None);

        _mockTokenVending.Verify(t => t.PrepareReadOnlyCloneConfigsAsync(
            It.IsAny<IReadOnlyList<ProviderConfig>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(RepositoryTokenScope.Push)]
    [InlineData(RepositoryTokenScope.Review)]
    [InlineData(RepositoryTokenScope.Read)]
    public async Task PrepareDispatchCoreAsync_ShouldVendTheRepositoryTokenWithTheRequestsScope(RepositoryTokenScope scope)
    {
        SetupConfigStore();
        CapturePreparedConfigs();

        await _infra.PrepareDispatchCoreAsync(CoreRequest(repoTokenScope: scope), CancellationToken.None);

        _mockTokenVending.Verify(t => t.PrepareAgentConfigsAsync(
            It.IsAny<IReadOnlyList<ProviderConfig>>(), RepoProviderId, scope, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()),
            Times.Once);
    }

    [Fact]
    public async Task BuildAsync_WithMissingBrainProvider_ExcludesBrainConfig()
    {
        // Setup with no brain config in the store
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { CreateConfig(RepoProviderId, ProviderKind.Repository) });
        // Brain not found in cached list, and DB fallback returns null
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync(BrainProviderId, ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, BrainProviderId, null, _logger, CancellationToken.None);

        // Brain is optional (required:false) — should gracefully exclude it
        result.Should().HaveCount(2);
        result.Should().NotContain(c => c.Id == BrainProviderId);
    }

    [Fact]
    public async Task BuildAsync_WithMissingRequiredRepoProvider_ThrowsInvalidOperationException()
    {
        // No configs in store
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ProviderConfig>());
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync(RepoProviderId, ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderConfig?)null);
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());

        var act = () => _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, null, _logger, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task BuildAsync_RepoConfigCarriesTemplateRequiredLabels()
    {
        SetupConfigStore();
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "T",
            IssueProviderId = "ip-1",
            RepoProviderId = RepoProviderId,
            Enabled = true,
            RequiredLabels = ["kiro", "dotnet"],
        };
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([template]);

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, null, _logger, CancellationToken.None);

        var repoConfig = result.Should().Contain(c => c.Id == RepoProviderId).Subject;
        repoConfig.RequiredLabels.Should().BeEquivalentTo(["kiro", "dotnet"],
            "template's RequiredLabels must be injected onto the repo config");
        // TODO: [WARNING] Only RequiredLabels is asserted. The other four fields copied from the
        // template by RepositorySettings.WithTemplateSettings (Secrets, SetupSteps, SteeringContent,
        // BlacklistedPaths) are not verified. A regression dropping any of those four from
        // WithTemplateSettings would not be caught by this test. Assert all five fields to fully
        // characterize the enrichment contract (TestQualityReviewer finding).
    }

    [Fact]
    public async Task BuildAsync_NullTemplate_ClearsSettingsOnRepoConfig()
    {
        // The raw repo config has RequiredLabels (simulates an old config not yet migrated),
        // but no template references this repo — enrichment must clear them.
        var repoConfigWithOldLabels = new ProviderConfig
        {
            Id = RepoProviderId,
            Kind = ProviderKind.Repository,
            ProviderType = "test",
            DisplayName = RepoProviderId,
            Settings = new Dictionary<string, string>(),
            RequiredLabels = ["old-label"],
        };
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { repoConfigWithOldLabels });
        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>()); // no template → null → five fields cleared

        var result = await _infra.BuildAgentProviderConfigsAsync(
            RepoProviderId, AgentConfig, null, null, _logger, CancellationToken.None);

        var repoConfig = result.Should().Contain(c => c.Id == RepoProviderId).Subject;
        repoConfig.RequiredLabels.Should().BeNull(
            "WithTemplateSettings(repoConfig, null) must clear RequiredLabels");
        // TODO: [WARNING] Only RequiredLabels is asserted. The other four fields cleared by
        // WithTemplateSettings(repoConfig, null) — Secrets, SetupSteps, SteeringContent,
        // BlacklistedPaths — are not verified. If WithTemplateSettings were changed to preserve
        // one of those four fields when template is null, this assertion would still pass.
        // Assert all five fields are null to fully characterize the contract.
    }

    // ── PrepareDispatchCoreAsync — token vending ──

    [Fact]
    public async Task PrepareDispatchCoreAsync_ShouldReturnTheTokenVendedConfigs()
    {
        SetupConfigStore();
        var request = CoreRequest();

        var vendedConfigs = new List<ProviderConfig>
        {
            CreateConfig("vended-repo", ProviderKind.Repository),
            CreateConfig("vended-agent", ProviderKind.Agent)
        }.AsReadOnly();
        IReadOnlyList<ProviderConfig>? rawConfigs = null;
        _mockTokenVending
            .Setup(t => t.PrepareAgentConfigsAsync(It.IsAny<IReadOnlyList<ProviderConfig>>(), RepoProviderId, It.IsAny<RepositoryTokenScope>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>()))
            .Callback<IReadOnlyList<ProviderConfig>, string, RepositoryTokenScope, CancellationToken, IReadOnlySet<string>?>(
                (configs, _, _, _, _) => rawConfigs = configs)
            .ReturnsAsync(vendedConfigs);

        var result = await _infra.PrepareDispatchCoreAsync(request, CancellationToken.None);

        // Should return the token-vended configs, not the raw ones
        result!.Value.ProviderConfigs.Should().BeSameAs(vendedConfigs);
        rawConfigs!.Select(c => c.Id).Should().Equal(RepoProviderId, AgentProviderId);
    }
}
