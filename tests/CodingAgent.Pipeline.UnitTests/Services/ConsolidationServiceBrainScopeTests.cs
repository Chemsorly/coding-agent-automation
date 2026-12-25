using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;
using Serilog;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// What a consolidation run works on, and which settings it runs with:
/// <list type="bullet">
///   <item>Brain consolidation works on a brain, which several templates can share, so one runs per brain at a time.</item>
///   <item>Brain consolidation writes to the brain, so it does not run from a template whose brain is read-only.</item>
///   <item>The work item's timeout comes from the live settings with the project's overrides (#3147).</item>
/// </list>
/// </summary>
public sealed class ConsolidationServiceBrainScopeTests
{
    private const string SharedBrain = "brain-shared";

    private static readonly PipelineJobTemplate TemplateA = new()
    {
        Id = "tmpl-a",
        Name = "Repo A",
        IssueProviderId = "ip-a",
        RepoProviderId = "rp-a",
        BrainProviderId = SharedBrain
    };

    private static readonly PipelineJobTemplate TemplateB = new()
    {
        Id = "tmpl-b",
        Name = "Repo B",
        IssueProviderId = "ip-b",
        RepoProviderId = "rp-b",
        BrainProviderId = SharedBrain
    };

    private readonly Mock<IProjectStore> _projectStore = new();
    private readonly Mock<IPipelineConfigStore> _configStore = new();
    private readonly Mock<IWorkDistributor> _distributor = new();
    private readonly List<JobDistributionRequest> _requests = [];

    private PipelineConfiguration _liveConfig = new() { AgentTimeout = TimeSpan.FromMinutes(60) };
    private PipelineProject _project = new() { Id = WellKnownIds.DefaultProjectId, Name = "Product", TemplateIds = [TemplateA.Id, TemplateB.Id] };
    private IReadOnlyList<PipelineJobTemplate> _templates = [TemplateA, TemplateB];

    public ConsolidationServiceBrainScopeTests()
    {
        _projectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<PipelineProject> { _project });
        _projectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _templates);
        _configStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _liveConfig);
        _distributor
            .Setup(d => d.DistributeAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<JobDistributionRequest, CancellationToken>((request, _) => _requests.Add(request))
            .ReturnsAsync(() => new DistributionResult(Success: true, WorkItemId: Guid.NewGuid().ToString(), ErrorMessage: null, Queued: true));
    }

    private ConsolidationService CreateSut()
    {
        // The bootstrap configuration deliberately differs from the live one: it must not be read.
        var bootstrap = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMinutes(30) };
        return new ConsolidationService(new ConsolidationServiceDependencies(
            new LoggerConfiguration().CreateLogger(),
            bootstrap,
            _projectStore.Object,
            WorkDistributor: _distributor.Object,
            PipelineConfigStore: _configStore.Object,
            ProviderConfigStore: _connections.Object));
    }

    // ── One brain consolidation per brain ───────────────────────────────────────

    [Fact]
    public async Task TriggerAsync_BrainConsolidation_TemplatesSharingABrainShareTheKey()
    {
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);
        await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateB.Id), CancellationToken.None);

        _requests.Select(r => r.IssueIdentifier.Value).Should().Equal(
            $"BrainConsolidation:{SharedBrain}", $"BrainConsolidation:{SharedBrain}");
        _requests.Should().OnlyContain(r => r.ConsolidationTemplateId == null, "a shared brain's review belongs to no template (spec 062)");
    }

    // ── Whose review it is (spec 062 DD8) ───────────────────────────────────────

    private readonly Mock<IProviderConfigStore> _connections = new();

    private void TheBrainBelongsTo(string? owner) =>
        _connections.Setup(c => c.GetProviderConfigByIdAsync(SharedBrain, ProviderKind.Repository, It.IsAny<CancellationToken>())).ReturnsAsync(
            new ProviderConfig
            {
                Id = SharedBrain, Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Team brain",
                RepositoryRole = RepositoryRole.Brain, OwnerProjectId = owner
            });

    private async Task<(JobDistributionRequest Request, ConsolidationTriggerResult Result)> TriggerAsync(ConsolidationRunType type)
    {
        var result = await CreateSut().TriggerAsync(type, new TemplateId(TemplateA.Id), CancellationToken.None);
        return (_requests.Should().ContainSingle().Subject, result!);
    }

    /// <summary>
    /// Every project admin can select a global brain and rename their project, so a review that ran with the first project's
    /// tools, secrets and time limit would be theirs to control.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("0a620000-0000-4000-8000-00000000000b")]
    public async Task ABrainTheProjectDoesNotOwn_IsReviewedWithoutProjectAndTemplate_AndWithTheGlobalTimeLimit(string? owner)
    {
        TheBrainBelongsTo(owner);
        _project = _project with { AgentTimeout = TimeSpan.FromMinutes(1) };

        var (request, result) = await TriggerAsync(ConsolidationRunType.BrainConsolidation);

        request.ProjectId.Should().BeNull();
        request.ProjectName.Should().BeNull();
        request.ConsolidationTemplateId.Should().BeNull();
        request.ConsolidationTemplateName.Should().Be("Team brain", "lists and titles still say what the run works on");
        request.TimeoutSeconds.Should().Be(3600, "one minute in a project would stop every review");
        request.BrainProviderConfigId.Should().Be(SharedBrain);
        request.RepoProviderConfigId.Should().Be(TemplateA.RepoProviderId, "a token refresh refuses an empty one");
        result.Should().BeEquivalentTo(new { TemplateId = (string?)null, TemplateName = "Team brain", ProjectId = (string?)null, ProjectName = (string?)null });
    }

    [Fact]
    public async Task ABrainTheProjectOwns_IsReviewedAsTheProjects()
    {
        TheBrainBelongsTo(_project.Id);
        _project = _project with { AgentTimeout = TimeSpan.FromMinutes(1) };

        var (request, result) = await TriggerAsync(ConsolidationRunType.BrainConsolidation);

        request.ProjectId.Should().Be(Guid.Parse(_project.Id));
        request.ProjectName.Should().Be(_project.Name);
        request.ConsolidationTemplateId.Should().Be(TemplateA.Id);
        request.ConsolidationTemplateName.Should().Be(TemplateA.Name);
        request.TimeoutSeconds.Should().Be(60);
        result.TemplateId.Should().Be(TemplateA.Id);
    }

    [Fact]
    public async Task ABrainWhoseConnectionIsMissing_IsNamedByItsId()
    {
        var (request, _) = await TriggerAsync(ConsolidationRunType.BrainConsolidation);

        request.ProjectId.Should().BeNull();
        request.ConsolidationTemplateName.Should().Be(SharedBrain);
    }

    [Fact]
    public async Task ARefactoringScan_StaysTheProjects()
    {
        TheBrainBelongsTo(null);

        var (request, _) = await TriggerAsync(ConsolidationRunType.RefactoringDetection);

        request.ProjectId.Should().Be(Guid.Parse(_project.Id));
        request.ConsolidationTemplateId.Should().Be(TemplateA.Id);
    }

    [Fact]
    public async Task TriggerAsync_RefactoringScan_KeyIsTheTemplate()
    {
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.RefactoringDetection, new TemplateId(TemplateA.Id), CancellationToken.None);

        _requests.Should().ContainSingle().Which.IssueIdentifier.Value.Should().Be($"RefactoringDetection:{TemplateA.Id}");
    }

    // ── A read-only brain is not consolidated ───────────────────────────────────

    [Fact]
    public async Task TriggerAsync_TemplateMarksItsBrainReadOnly_BrainConsolidationIsRejected()
    {
        _templates = [TemplateA with { BrainReadOnly = true }, TemplateB];
        var sut = CreateSut();

        var run = await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        run.Should().BeNull();
        _requests.Should().BeEmpty("no work item is created for a read-only brain");
    }

    [Fact]
    public async Task TriggerAsync_BrainReadOnlyGlobally_BrainConsolidationIsRejected()
    {
        _liveConfig = _liveConfig with { BrainReadOnly = true };
        var sut = CreateSut();

        var run = await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        run.Should().BeNull();
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TriggerAsync_ProjectReenablesBrainWrites_BrainConsolidationRuns()
    {
        _liveConfig = _liveConfig with { BrainReadOnly = true };
        _project = _project with { BrainReadOnly = false };
        TheBrainBelongsTo(_project.Id);
        var sut = CreateSut();

        var run = await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        run.Should().NotBeNull();
        _requests.Should().ContainSingle();
    }

    /// <summary>Its review runs with the global settings, so it could not push, and its failure would pause the automatic ones.</summary>
    [Fact]
    public async Task TriggerAsync_ProjectReenablesBrainWrites_ASharedBrainIsStillRejected()
    {
        _liveConfig = _liveConfig with { BrainReadOnly = true };
        _project = _project with { BrainReadOnly = false };
        TheBrainBelongsTo(null);

        var run = await CreateSut().TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        run.Should().BeNull();
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TriggerAsync_ReadOnlyBrain_RefactoringScanStillRuns()
    {
        _templates = [TemplateA with { BrainReadOnly = true }, TemplateB];
        var sut = CreateSut();

        var run = await sut.TriggerAsync(ConsolidationRunType.RefactoringDetection, new TemplateId(TemplateA.Id), CancellationToken.None);

        run.Should().NotBeNull("only brain consolidation writes to the brain");
    }

    // ── The work item's timeout comes from the live settings (#3147) ────────────

    [Fact]
    public async Task TriggerAsync_TimeoutComesFromTheLiveGlobalSettings()
    {
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        _requests.Should().ContainSingle().Which.TimeoutSeconds.Should().Be(3600);
    }

    [Fact]
    public async Task TriggerAsync_TimeoutAppliesTheProjectOverride()
    {
        _project = _project with { AgentTimeout = TimeSpan.FromMinutes(90) };
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.RefactoringDetection, new TemplateId(TemplateA.Id), CancellationToken.None);

        _requests.Should().ContainSingle().Which.TimeoutSeconds.Should().Be(5400);
    }

    [Fact]
    public async Task TriggerAsync_GlobalRun_UseTheGlobalTimeout()
    {
        _project = _project with { AgentTimeout = TimeSpan.FromMinutes(90) };
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, null, CancellationToken.None);

        _requests.Should().ContainSingle().Which.TimeoutSeconds.Should().Be(3600,
            "global runs have no template, so no project override applies");
    }

    [Fact]
    public async Task TriggerAsync_LeavesTheAgentRoutingToTheApi()
    {
        var sut = CreateSut();

        await sut.TriggerAsync(ConsolidationRunType.BrainConsolidation, new TemplateId(TemplateA.Id), CancellationToken.None);

        // Spec 053 req 4.2: the API routes the work item when it creates it; the Scheduler sends no selector or profile.
        var request = _requests.Should().ContainSingle().Subject;
        request.AgentSelector.Should().BeEmpty();
        request.ResolvedProfileId.Should().BeNull();
        request.Route.Should().BeNull();
    }
}
