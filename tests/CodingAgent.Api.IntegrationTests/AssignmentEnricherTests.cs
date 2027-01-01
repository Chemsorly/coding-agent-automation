using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Triage;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Moq;
using RoutingTable = CodingAgent.Pipeline.Models.AgentRouting;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// <see cref="AssignmentEnricher.EnrichAsync"/> (spec 053 design "Claim", DD6): the claim runs on the route pinned at
/// creation, or for an item queued before agent routing on the current routing; the profile must exist,
/// its job template must still be the one the item was queued for and must have a tool, and the built agent config's
/// Id must be unique. Each of those is <see cref="EnrichmentResult.Refused"/>; every other reason to serve no assignment
/// is <see cref="EnrichmentResult.Unavailable"/>. The repository template's stack labels pick the quality gates and
/// reviewers. Also the fresh configuration of an assignment, and the consolidation path.
/// </summary>
public sealed class AssignmentEnricherTests
{
    private const string ProfileId = "profile-1";
    private const string ProfileName = "Test Profile";
    private const string JobTemplate = AgentRoutingTestData.DefaultJobTemplate;

    /// <summary>The route the API pinned on the work item when it created it.</summary>
    private static readonly AgentRouteSnapshot PinnedRoute =
        new(ProfileId, ProfileName, JobTemplateProviderType.Kiro, "opus", "high", AgentRouteSource.GlobalDefault);

    // ── Controllable DispatchInfrastructure stub ───────────────────────────────────

    /// <summary>
    /// Subclass of DispatchInfrastructure that overrides the virtual PrepareDispatchCoreAsync
    /// without constructing real dependencies. This is the test seam.
    /// </summary>
    private sealed class StubDispatchInfrastructure : DispatchInfrastructure
    {
        private readonly Func<DispatchCoreRequest, CancellationToken, Task<CoreResult?>> _handler;

        public DispatchCoreRequest? CapturedRequest { get; private set; }

        public StubDispatchInfrastructure(Func<DispatchCoreRequest, CancellationToken, Task<CoreResult?>> handler)
            : base()  // protected no-arg ctor; real deps unused (PrepareDispatchCoreAsync is overridden)
        {
            _handler = handler;
        }

        internal override async Task<(IReadOnlyList<QualityGateConfiguration> QualityGates,
            IReadOnlyList<ReviewerConfiguration> Reviewers,
            DispatchInfrastructure.IssueContextResult IssueContext,
            IReadOnlyList<ProviderConfig> ProviderConfigs,
            PipelineConfiguration Config,
            bool ForceRefresh,
            string? StalenessSignal,
            int RefreshCount)?> PrepareDispatchCoreAsync(DispatchCoreRequest request, CancellationToken ct)
        {
            CapturedRequest = request;
            if (await _handler(request, ct) is not { } r)
                return null;
            return (r.QualityGates, r.Reviewers, r.IssueContext, r.ProviderConfigs, r.Config, false, null, 0);
        }

        /// <summary>The repository list <see cref="BuildProjectEpicContextAsync"/> returns (null: none usable).</summary>
        public DecompositionProjectContext? ProjectEpicContext { get; set; }

        public int ProjectEpicContextCalls { get; private set; }

        internal override Task<DecompositionProjectContext?> BuildProjectEpicContextAsync(
            PipelineProject project, Serilog.ILogger logger, CancellationToken ct)
        {
            ProjectEpicContextCalls++;
            return Task.FromResult(ProjectEpicContext);
        }

        /// <summary>The other repositories <see cref="BuildProjectReviewRepositoriesAsync"/> returns.</summary>
        public IReadOnlyList<RepositoryTarget> ProjectReviewRepositories { get; set; } = [];

        public string? ProjectReviewOwnRepository { get; private set; }

        public int ProjectReviewRepositoriesCalls { get; private set; }

        internal override Task<IReadOnlyList<RepositoryTarget>> BuildProjectReviewRepositoriesAsync(
            PipelineProject project, string ownRepoProviderId, Serilog.ILogger logger, CancellationToken ct)
        {
            ProjectReviewRepositoriesCalls++;
            ProjectReviewOwnRepository = ownRepoProviderId;
            return Task.FromResult(ProjectReviewRepositories);
        }

        /// <summary>The epic <see cref="ReadParentEpicScopeAsync"/> returns (null: the issue is part of none).</summary>
        public EpicScope? ParentEpicScope { get; set; }

        /// <summary>The arguments of the last <see cref="ReadParentEpicScopeAsync"/> call.</summary>
        public (string IssueProviderConfigId, IssueIdentifier Part, CancellationToken Token)? ParentEpicScopeRead { get; private set; }

        public int ParentEpicScopeCalls { get; private set; }

        internal override Task<EpicScope?> ReadParentEpicScopeAsync(
            string issueProviderConfigId, IssueIdentifier part, Serilog.ILogger logger, CancellationToken ct)
        {
            ParentEpicScopeCalls++;
            ParentEpicScopeRead = (issueProviderConfigId, part, ct);
            return Task.FromResult(ParentEpicScope);
        }

        /// <summary>The epic <see cref="ReadEpicScopeAsync"/> returns; null makes the read fail, as for an epic without parts.</summary>
        public EpicScope? ReviewedEpicScope { get; set; }

        /// <summary>The arguments of the last <see cref="ReadEpicScopeAsync"/> call.</summary>
        public (string IssueProviderConfigId, IssueDetail Epic, CancellationToken Token)? ReviewedEpicScopeRead { get; private set; }

        public int ReviewedEpicScopeCalls { get; private set; }

        internal override Task<EpicScope> ReadEpicScopeAsync(string issueProviderConfigId, IssueDetail epic, CancellationToken ct)
        {
            ReviewedEpicScopeCalls++;
            ReviewedEpicScopeRead = (issueProviderConfigId, epic, ct);
            return ReviewedEpicScope is { } scope
                ? Task.FromResult(scope)
                : Task.FromException<EpicScope>(new InvalidOperationException($"Epic {epic.Identifier} has no linked parts any more"));
        }
    }

    /// <summary>What the stub's <see cref="DispatchInfrastructure.PrepareDispatchCoreAsync"/> returns.</summary>
    private sealed record CoreResult(
        IReadOnlyList<QualityGateConfiguration> QualityGates,
        IReadOnlyList<ReviewerConfiguration> Reviewers,
        DispatchInfrastructure.IssueContextResult IssueContext,
        IReadOnlyList<ProviderConfig> ProviderConfigs,
        PipelineConfiguration Config);

    // ── Helpers ─────────────────────────────────────────────────────────────────────

    private static JobDistributionRequest MakeIdentity() => new()
    {
        IssueIdentifier = new IssueIdentifier("owner/repo#42"),
        IssueProviderConfigId = "issue-prov-1",
        RepoProviderConfigId = "repo-prov-1",
        InitiatedBy = "test",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = JobTemplate,
        ResolvedProfileId = ProfileId,
        Route = PinnedRoute,
        TimeoutSeconds = 3600,
        PayloadSchemaVersion = 1,
    };

    private static PipelineProject MakeProject() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = "Test Project",
        SteeringContent = "project-steering",
    };

    private static AgentProfile MakeProfile(
        string id = ProfileId, string jobTemplate = JobTemplate,
        IReadOnlyList<McpServerConfig>? mcpServers = null) =>
        AgentRoutingTestData.Profile(id, jobTemplate, id == ProfileId ? ProfileName : $"{id} profile",
            new Dictionary<string, string> { [ProviderSettingKeys.AgentName] = "dev" }, mcpServers);

    private static DispatchInfrastructure.IssueContextResult MakeIssueContext() =>
        new(
            IssueDetail: new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#42",
                Title = "Fix the crash",
                Description = "Bug description",
                Labels = []
            },
            ParsedIssue: new ParsedIssue
            {
                RequirementsSection = "Fix the crash",
                AcceptanceCriteria = []
            },
            IssueComments: [],
            ExistingAnalysis: null,
            ForceRefreshAnalysis: false,
            StalenessSignal: null,
            RefreshCount: 0);

    private static IReadOnlyList<ProviderConfig> MakeProviderConfigs(string steeringContent = "fresh-repo-steering") =>
    [
        new ProviderConfig
        {
            Id = "repo-prov-1",
            Kind = ProviderKind.Repository,
            DisplayName = "Test Repo",
            ProviderType = "GitHub",
            SteeringContent = steeringContent
        }
    ];

    /// <summary>The core result, with the agent config the enricher passed added as given, as the real infra does.</summary>
    private static CoreResult MakeCoreResult(DispatchCoreRequest request, IReadOnlyList<ProviderConfig>? providerConfigs = null) =>
        new([], [], MakeIssueContext(),
            [.. providerConfigs ?? MakeProviderConfigs(), .. request.AgentConfig is { } agent ? new[] { agent } : []],
            new PipelineConfiguration());

    /// <summary>A consolidation preparer that fails the test if it is called (implementation-path tests).</summary>
    private static Mock<IConsolidationJobPreparationService> MakeNoOpConsolidationPreparer()
    {
        var mock = new Mock<IConsolidationJobPreparationService>();
        mock.Setup(s => s.PrepareAsync(
                It.IsAny<ConsolidationRunType>(),
                It.IsAny<TemplateId?>(),
                It.IsAny<QueuedConnections>(),
                It.IsAny<ProviderConfig?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(
                "ConsolidationJobPreparationService.PrepareAsync was not expected to be called by this test."));
        return mock;
    }

    /// <summary>The enricher under test with its stubs; every part can be replaced per test.</summary>
    private sealed class Setup
    {
        public IReadOnlyList<AgentProfile> Profiles { get; init; } = [MakeProfile()];

        /// <summary>All templates: the repository template (stack labels, repository rows) and consolidation templates.</summary>
        public IReadOnlyList<PipelineJobTemplate> Templates { get; init; } = [];

        /// <summary>The project's templates (the decomposition tracker check).</summary>
        public IReadOnlyList<PipelineJobTemplate> ProjectTemplates { get; init; } = [];

        /// <summary>The stored routing table; null stores none.</summary>
        public RoutingTable? Routing { get; init; }

        public JobTemplateStore JobTemplates { get; init; } = AgentRoutingTestData.JobTemplates();

        public StubDispatchInfrastructure Infra { get; init; } =
            new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request)));

        public Mock<IConsolidationJobPreparationService> Preparer { get; init; } = MakeNoOpConsolidationPreparer();

        public IPipelineRunHistoryService? RunHistory { get; init; }

        /// <summary>Where triage assignments read the operator's report from; null: triage assignments cannot be enriched.</summary>
        public ITriageStore? TriageStore { get; init; }

        public Serilog.ILogger Logger { get; init; } = Serilog.Log.Logger;

        public AssignmentEnricher Build()
        {
            var profileStore = new Mock<IAgentProfileStore>();
            profileStore.Setup(s => s.LoadAgentProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Profiles);
            var projectStore = new Mock<IProjectStore>();
            projectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            projectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Templates);
            projectStore.Setup(s => s.LoadTemplatesForProjectAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ProjectTemplates);
            var db = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
            if (Routing is not null)
                AgentRoutingTestSupport.SeedRouting(db, Routing);

            return new AssignmentEnricher(
                Infra, profileStore.Object, Preparer.Object, projectStore.Object,
                new ConsolidationTemplateResolver(projectStore.Object), JobTemplates, Logger,
                new ConsolidationRunContextSources(RunHistory), TriageStore);
        }
    }

    private static JobDistributionRequest Enriched(EnrichmentResult result) =>
        result.Should().BeOfType<EnrichmentResult.Enriched>().Subject.Request;

    private static EnrichmentResult.Refused Refused(EnrichmentResult result, string reason)
    {
        var refused = result.Should().BeOfType<EnrichmentResult.Refused>().Subject;
        refused.Reason.Should().Be(reason);
        return refused;
    }

    private static PipelineJobTemplate RepoTemplate(
        IReadOnlyList<string>? stackLabels = null, IReadOnlyDictionary<WorkItemTaskType, AgentRoute>? rows = null) =>
        new()
        {
            Id = "t-repo",
            Name = "repo",
            IssueProviderId = "issue-prov-1",
            RepoProviderId = "repo-prov-1",
            Enabled = true,
            RequiredLabels = stackLabels,
            AgentRoutes = rows,
        };

    // ── Success path ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_Success_ReturnsEnrichedRequestWithFreshProviderConfigs()
    {
        var enricher = new Setup().Build();

        var result = Enriched(await enricher.EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        result.ProviderConfigs.Should().Contain(c => c.Id == "repo-prov-1", "fresh ProviderConfigs come from PrepareDispatchCoreAsync");
    }

    [Fact]
    public async Task EnrichAsync_ShouldReadOnlyWhatAPersonAccepted()
    {
        var setup = new Setup();
        var acceptedAt = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

        await setup.Build().EnrichAsync(MakeIdentity() with { AcceptedAt = acceptedAt }, MakeProject(), CancellationToken.None);

        setup.Infra.CapturedRequest!.OnlyAccepted.Should().BeTrue();
        setup.Infra.CapturedRequest.AcceptedAt.Should().Be(acceptedAt);
    }

    [Fact]
    public async Task EnrichAsync_PinnedRoute_BuildsTheAgentConfigFromTheProfileAndTheRoute()
    {
        var setup = new Setup();

        var result = Enriched(await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        var agentConfig = setup.Infra.CapturedRequest!.AgentConfig;
        agentConfig.Should().NotBeNull("spec 053 DD5: the agent config is built from the profile and its route");
        agentConfig!.Should().BeEquivalentTo(new
        {
            Id = ProfileId,
            Kind = ProviderKind.Agent,
            ProviderType = AgentToolCatalog.Kiro.ProviderConfigType,
        });
        agentConfig.Settings.Should().Contain(ProviderSettingKeys.Model, "opus")
            .And.Contain(ProviderSettingKeys.Effort, "high")
            .And.Contain(ProviderSettingKeys.AgentName, "dev");
        result.ResolvedProfileId.Should().Be(ProfileId);
        result.AgentProviderConfigId.Should().Be(ProfileId, "the agent looks its config up by this Id");
        result.Route.Should().Be(PinnedRoute);
    }

    [Fact]
    public async Task EnrichAsync_PinnedRouteWithLightValues_PutsThemInTheAgentConfigSettings()
    {
        var setup = new Setup();
        var identity = MakeIdentity() with { Route = PinnedRoute with { LightModel = "haiku", LightEffort = "low" } };

        Enriched(await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None));

        setup.Infra.CapturedRequest!.AgentConfig!.Settings.Should()
            .Contain(ProviderSettingKeys.LightModel, "haiku")
            .And.Contain(ProviderSettingKeys.LightEffort, "low")
            .And.Contain(ProviderSettingKeys.Model, "opus", "the route's own model stays");
    }

    [Fact]
    public async Task EnrichAsync_PinnedRouteWithoutLightValues_LeavesLightKeysOutOfTheAgentConfig_EvenWhenTheProfileHasThem()
    {
        var profile = MakeProfile() with
        {
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.LightModel] = "left-in-profile",
                [ProviderSettingKeys.LightEffort] = "low",
            },
        };
        var setup = new Setup { Profiles = [profile] };

        Enriched(await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        setup.Infra.CapturedRequest!.AgentConfig!.Settings.Keys.Should()
            .NotContain([ProviderSettingKeys.LightModel, ProviderSettingKeys.LightEffort]);
    }

    [Fact]
    public async Task EnrichAsync_PinnedRoute_IsNotResolvedAgain_WhenTheRoutingChanged()
    {
        // The default row now names another profile; the item keeps the route it was created with.
        var enricher = new Setup
        {
            Profiles = [MakeProfile(), MakeProfile("profile-2")],
            Routing = AgentRoutingTestData.Routing("profile-2", "sonnet"),
        }.Build();

        var result = Enriched(await enricher.EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        result.ResolvedProfileId.Should().Be(ProfileId);
        result.Route.Should().Be(PinnedRoute);
    }

    // Spec 056 DD3: the claim never resolves a route, even when the current routing would resolve one.
    [Fact]
    public async Task EnrichAsync_ItemWithoutAPinnedRoute_IsRefused_NoRoute_AlthoughTheRoutingResolves()
    {
        var setup = new Setup { Routing = AgentRoutingTestData.Routing(ProfileId, "sonnet", "low") };
        var identity = MakeIdentity() with { Route = null, ResolvedProfileId = null };

        var result = await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.NoRoute).Text.Should().Be("the work item was dispatched without an agent route");
        setup.Infra.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_Success_SetsRepoSteeringContentFromProviderConfig()
    {
        var setup = new Setup
        {
            Infra = new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request, MakeProviderConfigs("fresh-steering-content")))),
        };

        var result = Enriched(await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        result.RepoSteeringContent.Should().Be("fresh-steering-content",
            "RepoSteeringContent must be resolved from the fresh ProviderConfig matching RepoProviderConfigId");
    }

    [Fact]
    public async Task EnrichAsync_Success_SetsProjectSteeringContent()
    {
        var project = MakeProject() with { SteeringContent = "project-level-steering" };

        var result = Enriched(await new Setup().Build().EnrichAsync(MakeIdentity(), project, CancellationToken.None));

        result.ProjectSteeringContent.Should().Be("project-level-steering");
    }

    [Fact]
    public async Task EnrichAsync_Success_SetsIssueDetailFromContext()
    {
        var result = Enriched(await new Setup().Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        result.IssueDetail.Should().NotBeNull("IssueDetail must be populated from fresh issue context");
        result.IssueDetail!.Title.Should().Be("Fix the crash");
    }

    [Fact]
    public async Task EnrichAsync_MergesTheProfilesMcpServersWithTheProjects_ProjectWins()
    {
        var enricher = new Setup
        {
            Profiles = [MakeProfile(mcpServers:
            [
                new McpServerConfig { Name = "context7", Command = "uvx" },
                new McpServerConfig { Name = "web-search", Command = "uvx", Disabled = false },
            ])],
        }.Build();
        var project = MakeProject() with
        {
            McpServers = [new McpServerConfig { Name = "web-search", Command = "uvx", Disabled = true }],
        };

        var result = Enriched(await enricher.EnrichAsync(MakeIdentity(), project, CancellationToken.None));

        result.McpServers.Should().HaveCount(2);
        result.McpServers.Should().Contain(s => s.Name == "context7" && s.Command == "uvx");
        result.McpServers.Single(s => s.Name == "web-search").Disabled.Should().BeTrue("the project's server wins on a name clash");
    }

    [Fact]
    public async Task EnrichAsync_ProjectNotifications_NeverReachTheAssignment()
    {
        const string canaryUrl = "https://discord.com/api/webhooks/223456789012345678/canary-enricher-webhook-token-5c8d";
        const string destinationName = "team-canary";
        const string overrideTitle = "canary-override-title-7e2b";
        var project = MakeProject() with
        {
            Notifications = new ProjectNotifications
            {
                Destinations =
                [
                    new NotificationDestination
                    {
                        Id = Guid.NewGuid(),
                        Name = destinationName,
                        Type = NotificationTargets.Discord,
                        Url = canaryUrl,
                        Host = "discord.com",
                        Events = [NotificationEventKinds.RunFailed],
                        Enabled = true,
                    },
                ],
                Templates = new Dictionary<string, NotificationTemplate>
                {
                    [NotificationEventKinds.RunFailed] = new(overrideTitle, "body"),
                },
            },
        };

        var result = Enriched(await new Setup().Build().EnrichAsync(MakeIdentity(), project, CancellationToken.None));

        result.ProjectSteeringContent.Should().Be("project-steering", "the enricher must still process the project");
        var json = JsonSerializer.Serialize(result, PipelineJsonOptions.Default);
        json.Should().NotContain(canaryUrl).And.NotContain(destinationName).And.NotContain(overrideTitle);
    }

    // ── Stack labels (spec 053 DD7) ──────────────────────────────────────────────────

    /// <summary>
    /// The repository template's stack labels pick the quality gates and reviewers; the agent profile has no say.
    /// The stub runs a real <see cref="QualityGateResolver"/> on the stack labels it receives.
    /// </summary>
    [Fact]
    public async Task EnrichAsync_TheRepositoryTemplatesStackLabels_PickTheQualityGates()
    {
        var dotnetQgc = new QualityGateConfiguration { Id = "qgc-dotnet", DisplayName = ".NET", MatchLabels = ["dotnet"], Enabled = true };
        var pythonQgc = new QualityGateConfiguration { Id = "qgc-python", DisplayName = "Python", MatchLabels = ["python"], Enabled = true };
        var setup = new Setup
        {
            Templates = [RepoTemplate(stackLabels: ["dotnet", "dotnet10"])],
            Infra = new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request) with
            {
                QualityGates = new QualityGateResolver().Resolve([dotnetQgc, pythonQgc], request.StackLabels!),
            })),
        };

        var result = Enriched(await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        setup.Infra.CapturedRequest!.StackLabels.Should().Equal("dotnet", "dotnet10");
        result.QualityGateConfigs.Should().ContainSingle().Which.Id.Should().Be("qgc-dotnet");
    }

    [Fact]
    public async Task EnrichAsync_WithoutARepositoryTemplate_HasNoStackLabels()
    {
        var setup = new Setup();

        await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        setup.Infra.CapturedRequest!.StackLabels.Should().NotBeNull("an empty list resolves the label-less gates and reviewers")
            .And.BeEmpty();
    }

    [Fact]
    public async Task EnrichAsync_Success_PreservesIdentityFields()
    {
        var identity = MakeIdentity() with
        {
            RunId = "run-42",
            BrainProviderConfigId = "brain-prov-1",
            PipelineProviderConfigId = "pipeline-prov-1",
        };

        var result = Enriched(await new Setup().Build().EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.RunId.Should().Be("run-42", "RunId must be preserved from the identity payload");
        result.IssueProviderConfigId.Should().Be("issue-prov-1");
        result.RepoProviderConfigId.Should().Be("repo-prov-1");
        result.BrainProviderConfigId.Should().Be("brain-prov-1");
        result.PipelineProviderConfigId.Should().Be("pipeline-prov-1");
        result.AgentSelector.Should().Be(JobTemplate);
    }

    [Fact]
    public async Task EnrichAsync_Success_PassesCorrectCoreRequestToInfra()
    {
        var identity = MakeIdentity() with
        {
            IssueProviderConfigId = "iss-42",
            RepoProviderConfigId = "repo-77",
        };
        var setup = new Setup();

        await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        var captured = setup.Infra.CapturedRequest;
        captured.Should().NotBeNull();
        captured!.IssueProviderId.Value.Should().Be("iss-42");
        captured.RepoProviderId.Value.Should().Be("repo-77");
        captured.AdditionalRepoProviderIds.Should().BeNull("only a project epic clones other repositories");
        captured.PullRequest.Should().BeNull("only a review is about a pull request");
    }

    [Fact]
    public async Task EnrichAsync_Review_TakesItsContextFromThePullRequestItWasDispatchedWith()
    {
        // A review's subject is a pull request in the repository. In GitLab, and whenever the tracker is a
        // different system, the tracker's #5 is an unrelated issue, so the context never comes from it.
        var identity = MakeIdentity() with
        {
            IssueIdentifier = new IssueIdentifier("5"),
            IssueProviderConfigId = "repo-prov-1",
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "5", Title = "Add pagination", Description = "", Labels = [] },
            ReviewPrDescription = "Pages the API",
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = "https://gitlab.example.com/group/repo/-/merge_requests/5",
                BranchName = "feature/pages",
                IsDraft = false,
                Number = 5
            }
        };
        var setup = new Setup();

        await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        var pullRequest = setup.Infra.CapturedRequest!.PullRequest;
        pullRequest.Should().NotBeNull();
        pullRequest!.Identifier.Should().Be("5");
        pullRequest.Title.Should().Be("Add pagination");
        pullRequest.Description.Should().Be("Pages the API");
        pullRequest.Url.Should().Be("https://gitlab.example.com/group/repo/-/merge_requests/5");
    }

    [Fact]
    public async Task EnrichAsync_Rework_TakesItsContextFromThePullRequest_AndMayPush()
    {
        // A rework is about a pull request, like a review, and unlike a review it commits to the branch.
        var identity = MakeIdentity() with
        {
            IssueIdentifier = new IssueIdentifier("5"),
            IssueProviderConfigId = "repo-prov-1",
            TaskType = WorkItemTaskType.Rework,
            RunType = PipelineRunType.Rework,
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "5", Title = "Add pagination", Description = "", Labels = [] },
            ReviewPrDescription = "Pages the API",
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = "https://gitlab.example.com/group/repo/-/merge_requests/5",
                BranchName = "feature/pages",
                IsDraft = false,
                Number = 5
            }
        };
        var setup = new Setup();

        await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        var captured = setup.Infra.CapturedRequest!;
        captured.PullRequest.Should().NotBeNull("the tracker's #5 is an unrelated issue");
        captured.PullRequest!.Identifier.Should().Be("5");
        captured.PullRequest.Description.Should().Be("Pages the API");
        captured.RepoTokenScope.Should().Be(RepositoryTokenScope.Push);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Review_SubjectCarriesReviewPrAuthorVerified(bool value)
    {
        // The stored IssueDetail carries the opposite value, so a subject taken from it instead of from the
        // review's own flag fails in both rows. The stub turns the subject into the issue context, as the real
        // infrastructure does, so the enriched IssueDetail is what the enricher passed and not a fixture.
        var identity = MakeIdentity() with
        {
            IssueIdentifier = new IssueIdentifier("5"),
            IssueProviderConfigId = "repo-prov-1",
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            IssueDetail = new IssueDetail { IsAuthorVerified = !value, Identifier = "5", Title = "Add pagination", Description = "", Labels = [] },
            ReviewPrDescription = "Pages the API",
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = value,
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = "https://gitlab.example.com/group/repo/-/merge_requests/5",
                BranchName = "feature/pages",
                IsDraft = false,
                Number = 5
            }
        };
        var setup = new Setup
        {
            Infra = new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request) with
            {
                IssueContext = MakeIssueContext() with { IssueDetail = request.PullRequest! }
            })),
        };

        var result = Enriched(await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None));

        setup.Infra.CapturedRequest!.PullRequest!.IsAuthorVerified.Should().Be(value, "the subject handed to the dispatch core carries the review's flag");
        result.IssueDetail!.IsAuthorVerified.Should().Be(value, "the assignment's issue is that subject");
    }

    [Fact]
    public async Task OperatorTriage_SubjectIsVerified()
    {
        // An operator's own report is not outside text, so its subject counts as verified, and the flag must reach the
        // assignment through the pull-request-subject copy. The stub turns the subject into the issue context, as the
        // real infrastructure does, so the enriched IssueDetail is what the enricher passed and not a fixture.
        var project = MakeProject();
        var triage = new TriageRecord
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Source = TriageSource.Operator,
            Title = "Orders stuck in Pending",
            Request = new TriageRequest { Title = "Orders stuck in Pending", WhatHappened = "Paid but Pending", Expected = "Paid" },
            RequestedBy = "ben",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var store = new Mock<ITriageStore>();
        store.Setup(s => s.GetAsync(triage.Id, It.IsAny<CancellationToken>())).ReturnsAsync(triage);
        store.Setup(s => s.ListRecentAsync(
                project.Id, It.IsAny<DateTimeOffset>(), TriageConstants.MaxHistoryContext, triage.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var setup = new Setup
        {
            TriageStore = store.Object,
            Infra = new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request) with
            {
                IssueContext = MakeIssueContext() with { IssueDetail = request.PullRequest! }
            })),
        };
        setup.Infra.ProjectEpicContext = new DecompositionProjectContext
        {
            ProjectName = "Shop",
            Repositories = [new RepositoryTarget { TemplateName = "api", Description = "", RepoProviderId = "repo-prov-1" }],
        };
        var identity = MakeIdentity() with
        {
            TaskType = WorkItemTaskType.Triage,
            RunType = PipelineRunType.Triage,
            IssueIdentifier = TriageConstants.IssueIdentifierFor(triage.Id),
            IssueProviderConfigId = TriageConstants.ProviderConfigId,
            RunId = "run-1",
        };

        var result = Enriched(await setup.Build().EnrichAsync(identity, project, CancellationToken.None));

        TriageContextRenderer.ToIssueDetail(triage).IsAuthorVerified.Should().BeTrue("the renderer builds an operator's own form");
        setup.Infra.CapturedRequest!.PullRequest!.IsAuthorVerified.Should().BeTrue("the subject handed to the dispatch core is the operator's form");
        result.IssueDetail!.IsAuthorVerified.Should().BeTrue("the assignment's issue is the verified subject");
    }

    // ── Decomposition scope ──────────────────────────────────────────────────────────

    private static PipelineJobTemplate ApiTemplate() =>
        new() { Id = "t-api", Name = "api", IssueProviderId = "issue-api", RepoProviderId = "repo-api" };

    private static DecompositionProjectContext ShopProjectContext() => new()
    {
        ProjectName = "Shop",
        Repositories =
        [
            new RepositoryTarget { TemplateName = "api", Description = "", IssueProviderId = "issue-api", RepoProviderId = "repo-api" },
            new RepositoryTarget { TemplateName = "web", Description = "", IssueProviderId = "issue-web", RepoProviderId = "repo-web" }
        ]
    };

    private static JobDistributionRequest EpicIdentity(string issueProviderConfigId) => MakeIdentity() with
    {
        TaskType = WorkItemTaskType.Decomposition,
        IssueProviderConfigId = issueProviderConfigId,
        RepoProviderConfigId = "repo-api",
    };

    [Fact]
    public async Task EnrichAsync_ProjectEpic_UsesTheCurrentRepoListAndRequestsItsRepositoriesForCloning()
    {
        // An epic in its project's epic tracker is a project epic; the repo list comes from the current
        // configuration, not from the payload
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup();
        setup.Infra.ProjectEpicContext = ShopProjectContext();

        var result = Enriched(await setup.Build().EnrichAsync(EpicIdentity("issue-epics"), project, CancellationToken.None));

        setup.Infra.CapturedRequest!.AdditionalRepoProviderIds.Should().Equal("repo-api", "repo-web");
        result.ProjectContext.Should().BeSameAs(setup.Infra.ProjectEpicContext);
    }

    [Fact]
    public async Task EnrichAsync_RepoEpicWithAStaleRepoListInThePayload_DropsItAndClonesNothing()
    {
        // A WorkItem queued before the deploy carries a repo list, but its epic lives in a template's own tracker
        var identity = EpicIdentity("issue-api") with { ProjectContext = ShopProjectContext() };
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };

        var result = Enriched(await setup.Build().EnrichAsync(identity, project, CancellationToken.None));

        result.ProjectContext.Should().BeNull("a repo epic's sub-issues stay in its own tracker");
        setup.Infra.CapturedRequest!.AdditionalRepoProviderIds.Should().BeNull();
        setup.Infra.ProjectEpicContextCalls.Should().Be(0);
    }

    [Fact]
    public async Task EnrichAsync_ProjectEpicWithoutAUsableRepoList_IsUnavailable()
    {
        // Without the repo list the sub-issues would land in the epic tracker
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup();
        setup.Infra.ProjectEpicContext = null;

        var result = await setup.Build().EnrichAsync(EpicIdentity("issue-epics"), project, CancellationToken.None);

        result.Should().Be(EnrichmentResult.Unavailable.Instance, "not a routing reason: the agent retries (DD6)");
        setup.Infra.CapturedRequest.Should().BeNull("the job is not prepared at all");
    }

    [Fact]
    public async Task EnrichAsync_ProjectEpic_RepoListReadFails_IsUnavailable()
    {
        // The real infrastructure swallows a failed template read into "no repo list" (DD6: a 503, not a refusal).
        var configStore = new Mock<IConfigurationStore>();
        configStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("DB timeout"));
        var infra = new DispatchInfrastructure(
            Mock.Of<ITokenVendingService>(), Mock.Of<IProviderFactory>(), Mock.Of<ILabelService>(),
            new DispatchResolutionService(new QualityGateResolver(), new ReviewerResolver(), configStore.Object));
        var profileStore = new Mock<IAgentProfileStore>();
        profileStore.Setup(s => s.LoadAgentProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([MakeProfile()]);
        var projectStore = new Mock<IProjectStore>();
        projectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var enricher = new AssignmentEnricher(
            infra, profileStore.Object, MakeNoOpConsolidationPreparer().Object, projectStore.Object,
            new ConsolidationTemplateResolver(projectStore.Object),
            AgentRoutingTestData.JobTemplates(), Serilog.Log.Logger);
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics", TemplateIds = ["t-api"] };

        var result = await enricher.EnrichAsync(EpicIdentity("issue-epics"), project, CancellationToken.None);

        result.Should().Be(EnrichmentResult.Unavailable.Instance);
    }

    [Fact]
    public async Task EnrichAsync_EpicInNeitherTheEpicTrackerNorATemplateTracker_IsUnavailable()
    {
        // The project's epic tracker changed after the WorkItem was queued; the epic's sub-issues would land where
        // nothing polls
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };

        var result = await setup.Build().EnrichAsync(EpicIdentity("issue-old-epics"), project, CancellationToken.None);

        result.Should().Be(EnrichmentResult.Unavailable.Instance);
        setup.Infra.CapturedRequest.Should().BeNull("the job is not prepared at all");
    }

    // ── Refusals (spec 053 design "Claim") ───────────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_PinnedProfileGone_IsRefused_ProfileUnavailable()
    {
        var setup = new Setup { Profiles = [MakeProfile("profile-other")] };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.ProfileUnavailable).Text
            .Should().Be($"agent profile '{ProfileName}' no longer exists");
        setup.Infra.CapturedRequest.Should().BeNull("a refused claim prepares nothing");
    }

    [Fact]
    public async Task EnrichAsync_TheProfilesJobTemplateChangedSinceQueueing_IsRefused_TemplateChanged()
    {
        var setup = new Setup
        {
            Profiles = [MakeProfile(jobTemplate: "java,opencode")],
            JobTemplates = AgentRoutingTestData.JobTemplates((JobTemplate, JobTemplateProviderType.Kiro), ("java,opencode", JobTemplateProviderType.Opencode)),
        };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.TemplateChanged).Text
            .Should().Be($"the route now names job template java,opencode; the work was queued for {JobTemplate}");
        setup.Infra.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_TheJobTemplateIsGone_IsRefused_NoTool()
    {
        var setup = new Setup { JobTemplates = AgentRoutingTestData.JobTemplates(("java,opencode", JobTemplateProviderType.Opencode)) };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.NoTool).Text
            .Should().Be($"Job template {JobTemplate} of agent profile '{ProfileName}' has no providerType");
        setup.Infra.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_TheJobTemplateHasNoProviderType_IsRefused_NoTool()
    {
        var setup = new Setup { JobTemplates = AgentRoutingTestData.JobTemplates((JobTemplate, "")) };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.NoTool);
    }

    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Review)]
    [InlineData(WorkItemTaskType.Decomposition)]
    [InlineData(WorkItemTaskType.Triage)]
    [InlineData(WorkItemTaskType.Consolidation)]
    public async Task EnrichAsync_ItemQueuedBeforeAgentRouting_WithoutARoute_IsRefused_NoRoute(WorkItemTaskType taskType)
    {
        // D15: nothing picks a profile no route names, at claim either.
        var setup = new Setup { Routing = RoutingTable.Empty, Preparer = new Mock<IConsolidationJobPreparationService>() };
        var identity = MakeIdentity() with { TaskType = taskType, Route = null, ResolvedProfileId = null };

        var result = await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.NoRoute).Text.Should().Be("the work item was dispatched without an agent route");
        setup.Infra.CapturedRequest.Should().BeNull();
        setup.Preparer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnrichAsync_TheAgentConfigIdCollidesWithAnotherProviderConfig_IsRefused_ConfigCollision()
    {
        // The agent takes the first provider config with its Id, so a clash would hand it the wrong config.
        var clash = new ProviderConfig { Id = ProfileId, Kind = ProviderKind.Repository, DisplayName = "clash", ProviderType = "GitHub" };
        var setup = new Setup
        {
            Infra = new((request, _) => Task.FromResult<CoreResult?>(MakeCoreResult(request, [.. MakeProviderConfigs(), clash]))),
        };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.ConfigCollision).Text
            .Should().Be($"agent config Id {ProfileId} collides with another provider config");
    }

    // ── Project review ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Review)]
    public async Task EnrichAsync_ProjectReviewOn_AddsTheReviewersAndTheOtherRepositoriesToClone(WorkItemTaskType taskType)
    {
        var identity = MakeIdentity() with { TaskType = taskType };
        var project = MakeProject() with { ProjectReviewEnabled = true };
        var setup = new Setup();
        setup.Infra.ProjectReviewRepositories =
        [
            new RepositoryTarget { TemplateName = "api", Description = "", RepoProviderId = "repo-api" },
            new RepositoryTarget { TemplateName = "mobile", Description = "", RepoProviderId = "repo-mobile" }
        ];

        var result = Enriched(await setup.Build().EnrichAsync(identity, project, CancellationToken.None));

        var reviewer = result.ProjectReviewers.Should().ContainSingle().Subject;
        reviewer.Name.Should().Be(PipelineConfigurationDefaults.DefaultProjectReviewerName);
        reviewer.Prompt.Should().Be(PipelineConfigurationDefaults.DefaultProjectReviewPrompt);
        result.ProjectReviewRepositories!.Select(r => r.TemplateName).Should().Equal("api", "mobile");
        setup.Infra.ProjectReviewOwnRepository.Should().Be("repo-prov-1", "the run's own repository is the workspace, not a clone");
        setup.Infra.CapturedRequest!.AdditionalRepoProviderIds.Should().Equal(["repo-api", "repo-mobile"],
            "the other repositories get clone-only provider configs");
    }

    [Fact]
    public async Task EnrichAsync_ProjectReviewOff_AddsNoReviewersAndClonesNothing()
    {
        var project = MakeProject() with
        {
            ProjectReviewers = [new ReviewAgent { Name = "Product", Prompt = "Check it" }]
        };
        var setup = new Setup();

        var result = Enriched(await setup.Build().EnrichAsync(MakeIdentity(), project, CancellationToken.None));

        result.ProjectReviewers.Should().BeEmpty();
        result.ProjectReviewRepositories.Should().BeNull();
        setup.Infra.ProjectReviewRepositoriesCalls.Should().Be(0);
        setup.Infra.CapturedRequest!.AdditionalRepoProviderIds.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_RepoEpicDecomposition_GetsNoProjectReview()
    {
        // A decomposition has no code review, so it gets no project reviewers even when the project review is on
        var identity = MakeIdentity() with { TaskType = WorkItemTaskType.Decomposition };
        var project = MakeProject() with { ProjectReviewEnabled = true };
        var setup = new Setup { ProjectTemplates = [RepoTemplate()] };

        var result = Enriched(await setup.Build().EnrichAsync(identity, project, CancellationToken.None));

        result.ProjectReviewers.Should().BeEmpty();
        setup.Infra.ProjectReviewRepositoriesCalls.Should().Be(0);
        setup.Infra.CapturedRequest!.AdditionalRepoProviderIds.Should().BeNull("a repo epic clones no other repository");
    }

    // ── Feedback category labels of earlier runs ──────────────────────────────────

    [Fact]
    public async Task EnrichAsync_ImplementationTask_SendsTheFeedbackLabelsOfTheProject()
    {
        var project = MakeProject();
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.ProjectId == project.Id), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items =
                [
                    new PipelineRunSummary
                    {
                        RunId = "earlier-run",
                        IssueIdentifier = "owner/repo#1",
                        IssueTitle = "Earlier issue",
                        FinalStep = PipelineStep.Completed,
                        Feedback = new RunFeedback
                        {
                            Outcome = FeedbackOutcome.Success,
                            CollectedAtUtc = DateTime.UtcNow,
                            Harness = new HarnessFeedback { Category = "missing file context" },
                            Issue = new IssueFeedback { Category = "unclear criteria" },
                        },
                    },
                ],
                Page = 1,
                PageSize = 50,
                HasMore = false,
            });
        var identity = MakeIdentity() with { ProjectId = Guid.Parse(project.Id) };
        var enricher = new Setup { RunHistory = history.Object }.Build();

        var result = Enriched(await enricher.EnrichAsync(identity, project, CancellationToken.None));

        result.PreviousFeedbackCategories.Should().NotBeNull();
        result.PreviousFeedbackCategories!.Harness.Should().Equal("missing file context");
        result.PreviousFeedbackCategories.Issue.Should().Equal("unclear criteria");
    }

    [Fact]
    public async Task EnrichAsync_ImplementationTaskWithoutProject_ReadsNoFeedbackLabels()
    {
        var history = new Mock<IPipelineRunHistoryService>();
        var identity = MakeIdentity() with { ProjectId = null };
        var enricher = new Setup { RunHistory = history.Object }.Build();

        var result = Enriched(await enricher.EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.PreviousFeedbackCategories.Should().BeNull();
        history.Invocations.Should().BeEmpty("labels must not cross projects, so a run without a project reads none");
    }

    [Fact]
    public async Task EnrichAsync_ReviewTask_ReadsNoFeedbackLabels()
    {
        var project = MakeProject();
        var history = new Mock<IPipelineRunHistoryService>();
        var identity = MakeIdentity() with { TaskType = WorkItemTaskType.Review, ProjectId = Guid.Parse(project.Id) };
        var enricher = new Setup { RunHistory = history.Object }.Build();

        var result = Enriched(await enricher.EnrichAsync(identity, project, CancellationToken.None));

        result.PreviousFeedbackCategories.Should().BeNull();
        history.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task EnrichAsync_ImplementationTask_FeedbackHistoryFails_StillEnriches()
    {
        var project = MakeProject();
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("database timeout"));
        var logger = new Mock<Serilog.ILogger>();
        var identity = MakeIdentity() with { ProjectId = Guid.Parse(project.Id) };
        var enricher = new Setup { RunHistory = history.Object, Logger = logger.Object }.Build();

        var result = Enriched(await enricher.EnrichAsync(identity, project, CancellationToken.None));

        result.PreviousFeedbackCategories.Should().BeNull();
        history.Verify(h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()), Times.Once);
        logger.Verify(
            l => l.Warning(It.Is<Exception>(e => e is TimeoutException), It.IsAny<string>(), project.Id, identity.IssueIdentifier),
            Times.Once);
    }

    [Fact]
    public async Task EnrichAsync_ImplementationTask_FeedbackHistoryCancelled_Propagates()
    {
        var project = MakeProject();
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var identity = MakeIdentity() with { ProjectId = Guid.Parse(project.Id) };
        var enricher = new Setup { RunHistory = history.Object }.Build();

        var act = () => enricher.EnrichAsync(identity, project, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── The epic of the run's issue ──────────────────────────────────────────────────

    private static EpicScope MakeEpicScope() => new()
    {
        Identifier = "7",
        Title = "Rebuild the checkout",
        Parts = [new EpicPart { Identifier = "41", Title = "Cart" }, new EpicPart { Identifier = "42", Title = "Payment" }],
    };

    [Fact]
    public async Task EnrichAsync_ImplementationRun_CarriesTheEpicScope()
    {
        var epic = MakeEpicScope();
        var setup = new Setup();
        setup.Infra.ParentEpicScope = epic;
        var identity = MakeIdentity();
        using var claim = new CancellationTokenSource();

        var result = Enriched(await setup.Build().EnrichAsync(identity, MakeProject(), claim.Token));

        result.EpicScope.Should().BeSameAs(epic);
        setup.Infra.ParentEpicScopeCalls.Should().Be(1);
        setup.Infra.ParentEpicScopeRead.Should().Be(("issue-prov-1", identity.IssueIdentifier, claim.Token),
            "the read asks the run's own tracker about the run's own issue, and ends when the claim is aborted");
    }

    [Fact]
    public async Task EnrichAsync_ReviewRun_DoesNotReadTheEpic()
    {
        var setup = new Setup();
        setup.Infra.ParentEpicScope = MakeEpicScope();
        var identity = MakeIdentity() with { TaskType = WorkItemTaskType.Review };

        var result = Enriched(await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.EpicScope.Should().BeNull();
        setup.Infra.ParentEpicScopeCalls.Should().Be(0);
    }

    [Fact]
    public async Task EnrichAsync_DecompositionRun_DoesNotReadTheEpic()
    {
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };
        setup.Infra.ParentEpicScope = MakeEpicScope();

        var result = Enriched(await setup.Build().EnrichAsync(EpicIdentity("issue-api"), project, CancellationToken.None));

        result.EpicScope.Should().BeNull("only implementation runs get the scope");
        setup.Infra.ParentEpicScopeCalls.Should().Be(0);
    }

    // ── The epic an epic review is about ─────────────────────────────────────────────

    private static JobDistributionRequest EpicReviewIdentity() =>
        EpicIdentity("issue-api") with { RunType = PipelineRunType.EpicReview };

    [Fact]
    public async Task EnrichAsync_EpicReview_CarriesTheEpicWithItsParts()
    {
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };
        var epic = MakeEpicScope();
        setup.Infra.ReviewedEpicScope = epic;
        using var claim = new CancellationTokenSource();

        var result = Enriched(await setup.Build().EnrichAsync(EpicReviewIdentity(), project, claim.Token));

        result.EpicScope.Should().BeSameAs(epic);
        setup.Infra.ReviewedEpicScopeRead.Should().Be(("issue-api", result.IssueDetail, claim.Token),
            "the read asks the run's own tracker about the run's own issue, and ends when the claim is aborted");
        setup.Infra.ParentEpicScopeCalls.Should().Be(0);
    }

    [Fact]
    public async Task EnrichAsync_EpicReview_PartsCannotBeRead_Throws()
    {
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };

        var enrich = () => setup.Build().EnrichAsync(EpicReviewIdentity(), project, CancellationToken.None);

        await enrich.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Epic owner/repo#42 has no linked parts any more");
    }

    [Theory]
    [InlineData(WorkItemTaskType.Decomposition, PipelineRunType.DecompositionAnalysis)]
    [InlineData(WorkItemTaskType.Decomposition, PipelineRunType.Decomposition)]
    [InlineData(WorkItemTaskType.Review, PipelineRunType.EpicReview)]
    public async Task EnrichAsync_AnyOtherRun_DoesNotReadTheParts(WorkItemTaskType taskType, PipelineRunType runType)
    {
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup { ProjectTemplates = [ApiTemplate()] };
        var identity = EpicIdentity("issue-api") with { TaskType = taskType, RunType = runType };

        var result = Enriched(await setup.Build().EnrichAsync(identity, project, CancellationToken.None));

        result.EpicScope.Should().BeNull();
        setup.Infra.ReviewedEpicScopeCalls.Should().Be(0);
    }

    // ── PrepareDispatchCoreAsync returns null ─────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_PrepareDispatchCoreReturnsNull_IsUnavailable()
    {
        // E.g. the issue provider config is gone: not a routing reason, so the agent retries.
        var setup = new Setup { Infra = new((_, _) => Task.FromResult<CoreResult?>(null)) };

        var result = await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        result.Should().Be(EnrichmentResult.Unavailable.Instance);
    }

    // ── Exception propagation path ────────────────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_InfraThrows_PropagatesException()
    {
        // A transient failure propagates so GetAssignment answers 503 and the agent retries.
        var setup = new Setup { Infra = new((_, _) => throw new TimeoutException("DB connection timeout")) };

        var act = () => setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*DB connection timeout*");
    }

    [Fact]
    public async Task EnrichAsync_OperationCanceledException_IsNotSwallowed()
    {
        var setup = new Setup { Infra = new((_, _) => throw new OperationCanceledException()) };

        var act = () => setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "cancellation must not be swallowed by the catch-all in EnrichAsync");
    }

    // ── Null-argument guards ──────────────────────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_NullIdentity_ThrowsArgumentNullException()
    {
        var act = () => new Setup().Build().EnrichAsync(null!, MakeProject(), CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("identity");
    }

    [Fact]
    public async Task EnrichAsync_NullProject_ThrowsArgumentNullException()
    {
        var act = () => new Setup().Build().EnrichAsync(MakeIdentity(), null!, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("project");
    }

    // ── Protected logger-only constructor ─────────────────────────────────────────

    [Fact]
    public void ProtectedCtor_NullLogger_FallsBackToSerilogLogLogger()
    {
        var enricherSubclass = new NullLoggerEnricher(null!);
        enricherSubclass.Should().NotBeNull();
    }

    private sealed class NullLoggerEnricher : AssignmentEnricher
    {
        // Calls the protected logger-only constructor (which handles null logger)
        public NullLoggerEnricher(Serilog.ILogger logger) : base(logger) { }
    }

    // ── Consolidation task type path ──────────────────────────────────────────────

    private static JobDistributionRequest MakeConsolidationIdentity(
        ConsolidationRunType runType = ConsolidationRunType.BrainConsolidation,
        string? templateId = "tmpl-1",
        bool autoDispatch = false) => MakeIdentity() with
        {
            TaskType = WorkItemTaskType.Consolidation,
            ConsolidationRunType = runType,
            ConsolidationTemplateId = templateId,
            AutoDispatch = autoDispatch,
        };

    private static ConsolidationJobPreparationResult MakeConsolidationPreparationResult(
        string repoProviderConfigId = "repo-prov-1",
        string steeringContent = "repo-steering",
        string? brainProviderConfigId = null) =>
        new()
        {
            ProviderConfigs =
            [
                new ProviderConfig
                {
                    Id = repoProviderConfigId,
                    Kind = ProviderKind.Repository,
                    DisplayName = "Test Repo",
                    ProviderType = "GitHub",
                    SteeringContent = steeringContent,
                }
            ],
            RepoProviderConfigId = repoProviderConfigId,
            PipelineConfiguration = new PipelineConfiguration(),
            BrainProviderConfigId = brainProviderConfigId,
        };

    /// <summary>A preparer returning <paramref name="result"/>; dispatch infra must not be called for consolidation.</summary>
    private static Setup ConsolidationSetup(
        ConsolidationJobPreparationResult? result = null,
        IPipelineRunHistoryService? runHistory = null,
        IReadOnlyList<AgentProfile>? profiles = null,
        IReadOnlyList<PipelineJobTemplate>? templates = null,
        RoutingTable? routing = null)
    {
        var preparer = new Mock<IConsolidationJobPreparationService>();
        preparer.Setup(s => s.PrepareAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<TemplateId?>(), It.IsAny<QueuedConnections>(), It.IsAny<ProviderConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result ?? MakeConsolidationPreparationResult());
        return new Setup
        {
            Infra = new((_, _) => throw new InvalidOperationException(
                "DispatchInfrastructure.PrepareDispatchCoreAsync must not be called for consolidation tasks.")),
            Preparer = preparer,
            RunHistory = runHistory,
            Profiles = profiles ?? [MakeProfile()],
            Templates = templates ?? [],
            Routing = routing,
        };
    }

    /// <summary>The arguments of the preparer's one call.</summary>
    private static (ConsolidationRunType Type, TemplateId? TemplateId, ProviderConfig? AgentConfig) PrepareCall(Setup setup)
    {
        var call = setup.Preparer.Invocations.Should().ContainSingle().Subject;
        return ((ConsolidationRunType)call.Arguments[0], (TemplateId?)call.Arguments[1], (ProviderConfig?)call.Arguments[3]);
    }

    private static PipelineRunSummary MakeConsolidationRunSummary(string scopeKey, DateTimeOffset completedAt) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = new IssueIdentifier(scopeKey),
        IssueTitle = scopeKey,
        FinalStep = PipelineStep.Completed,
        CompletedAtOffset = completedAt,
    };

    private static Mock<IPipelineRunHistoryService> MakeRunHistory(
        IReadOnlyList<PipelineRunSummary> successfulConsolidations)
    {
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.Page == 1 && !q.FeedbackOnly && q.FinalStep == PipelineStep.Completed
                    && q.ProjectId == null && q.Since == null && q.RunType == PipelineRunType.Consolidation),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = successfulConsolidations, Page = 1, PageSize = 100, HasMore = false });
        return history;
    }

    /// <summary>
    /// Spec 062 DD8: the review of a shared brain is queued without project and template, and then nothing of a project
    /// reaches it. Its brain is the queued one, whatever a template names now.
    /// </summary>
    [Fact]
    public async Task EnrichAsync_AReviewWithoutProjectAndTemplate_GetsNoToolsSteeringOrSecretsOfAProject()
    {
        var identity = MakeConsolidationIdentity() with
        {
            ProjectId = null, ConsolidationTemplateId = null, RepoProviderConfigId = "rp-queued", BrainProviderConfigId = "brain-queued"
        };
        var profileServer = new McpServerConfig { Name = "from-profile" };
        var setup = ConsolidationSetup(profiles: [MakeProfile(mcpServers: [profileServer])]);
        var enricher = setup.Build();

        // The project a request without one gets (WorkItemAgentEndpoints.BuildMinimalProject).
        var result = Enriched(await enricher.EnrichAsync(identity, new PipelineProject { Id = "", Name = "" }, CancellationToken.None));
        var message = await enricher.InjectProjectSecretsAsync(
            CodingAgent.Orchestration.Dispatch.JobAssignmentMessageFactory.BuildJobAssignmentMessage(Guid.NewGuid(), result), result, CancellationToken.None);

        setup.Preparer.Invocations.Single().Arguments[2].Should().Be(new QueuedConnections("rp-queued", "brain-queued"));
        result.McpServers.Should().ContainSingle().Which.Name.Should().Be("from-profile");
        result.ProjectSteeringContent.Should().BeNull();
        message.ProjectSecrets.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_SetsLastSuccessfulRunOfTheSameScope()
    {
        // The work item key "{type}:{scope}" is also the issue identifier of the consolidation's run history entries
        var identity = MakeConsolidationIdentity() with { IssueIdentifier = new IssueIdentifier("BrainConsolidation:brain-1") };
        var latest = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var history = MakeRunHistory(
        [
            MakeConsolidationRunSummary("BrainConsolidation:brain-1", latest.AddDays(-3)),
            MakeConsolidationRunSummary("BrainConsolidation:brain-2", latest.AddDays(1)),
            MakeConsolidationRunSummary("BrainConsolidation:brain-1", latest),
        ]);

        var result = Enriched(await ConsolidationSetup(runHistory: history.Object).Build()
            .EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.ConsolidationLastSuccessfulRunUtc.Should().Be(latest);
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_RunHistoryFails_StillEnrichesWithoutIt()
    {
        var history = new Mock<IPipelineRunHistoryService>();
        history
            .Setup(h => h.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("DB timeout"));

        var result = Enriched(await ConsolidationSetup(runHistory: history.Object).Build()
            .EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None));

        result.ConsolidationLastSuccessfulRunUtc.Should().BeNull("the run history only adds context; dispatch must not fail on it");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_PassesTheBuiltAgentConfigToThePreparer_NotDispatchInfra()
    {
        var setup = ConsolidationSetup();

        Enriched(await setup.Build().EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None));

        var (_, _, agentConfig) = PrepareCall(setup);
        agentConfig.Should().NotBeNull("spec 053 DD5: the consolidation runs on the routed profile's config");
        agentConfig!.Id.Should().Be(ProfileId);
        agentConfig.Settings.Should().Contain(ProviderSettingKeys.Model, "opus").And.Contain(ProviderSettingKeys.Effort, "high");
        setup.Infra.CapturedRequest.Should().BeNull(
            "DispatchInfrastructure.PrepareDispatchCoreAsync must NOT be called for consolidation tasks");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_ReturnsThePreparersProviderConfigs()
    {
        var prepResult = MakeConsolidationPreparationResult(repoProviderConfigId: "repo-prov-consolidation");

        var result = Enriched(await ConsolidationSetup(prepResult).Build()
            .EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None));

        result.ProviderConfigs.Should().BeEquivalentTo(prepResult.ProviderConfigs);
        result.RepoProviderConfigId.Should().Be("repo-prov-consolidation",
            "RepoProviderConfigId must be set from the consolidation preparation result");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_SetsPipelineConfiguration()
    {
        var prepResult = new ConsolidationJobPreparationResult
        {
            ProviderConfigs = [],
            RepoProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration { AgentTimeout = TimeSpan.FromHours(2) },
        };

        var result = Enriched(await ConsolidationSetup(prepResult).Build()
            .EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None));

        result.PipelineConfiguration!.AgentTimeout.Should().Be(TimeSpan.FromHours(2),
            "PipelineConfiguration must reflect the per-template config from ConsolidationJobPreparationService");
    }

    [Theory]
    [InlineData("tmpl-abc-123")]
    [InlineData(null)]
    public async Task EnrichAsync_ConsolidationTask_PassesTheRunTypeAndTemplateIdToThePreparer(string? templateId)
    {
        var setup = ConsolidationSetup();
        var identity = MakeConsolidationIdentity(runType: ConsolidationRunType.RefactoringDetection, templateId: templateId);

        await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        var (type, passedTemplateId, _) = PrepareCall(setup);
        type.Should().Be(ConsolidationRunType.RefactoringDetection);
        passedTemplateId?.Value.Should().Be(templateId);
        if (templateId is null)
            passedTemplateId.Should().BeNull("a global run has no template");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_SetsTheRoutedProfile()
    {
        var result = Enriched(await ConsolidationSetup().Build()
            .EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None));

        result.ResolvedProfileId.Should().Be(ProfileId);
        result.AgentProviderConfigId.Should().Be(ProfileId,
            "AgentProviderConfigId is the built agent config's Id, never the repository provider");
        result.Route.Should().Be(PinnedRoute);
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_SetsProjectSteeringContent()
    {
        var project = MakeProject() with { SteeringContent = "consolidation-project-steering" };

        var result = Enriched(await ConsolidationSetup().Build().EnrichAsync(MakeConsolidationIdentity(), project, CancellationToken.None));

        result.ProjectSteeringContent.Should().Be("consolidation-project-steering");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_PreservesConsolidationIdentityFields()
    {
        var identity = MakeConsolidationIdentity(
            runType: ConsolidationRunType.RefactoringDetection,
            templateId: "tmpl-preserve",
            autoDispatch: true) with
        { IssueDetail = null };

        var result = Enriched(await ConsolidationSetup().Build().EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.TaskType.Should().Be(WorkItemTaskType.Consolidation);
        result.ConsolidationRunType.Should().Be(ConsolidationRunType.RefactoringDetection);
        result.ConsolidationTemplateId.Should().Be("tmpl-preserve");
        result.AutoDispatch.Should().BeTrue();
        result.IssueDetail.Should().BeNull("consolidation agents do not fetch or process issues");
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_ProfileGone_IsRefused_WithoutCallingThePreparer()
    {
        var setup = ConsolidationSetup(profiles: [MakeProfile("profile-other")]);

        var result = await setup.Build().EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.ProfileUnavailable);
        setup.Preparer.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationTask_AgentConfigIdCollision_IsRefused()
    {
        var prepResult = MakeConsolidationPreparationResult(repoProviderConfigId: ProfileId) with
        {
            ProviderConfigs =
            [
                new ProviderConfig { Id = ProfileId, Kind = ProviderKind.Repository, DisplayName = "clash", ProviderType = "GitHub" },
                new ProviderConfig { Id = ProfileId, Kind = ProviderKind.Agent, DisplayName = "agent", ProviderType = "KiroCli" },
            ],
        };

        var result = await ConsolidationSetup(prepResult).Build()
            .EnrichAsync(MakeConsolidationIdentity(), MakeProject(), CancellationToken.None);

        Refused(result, AgentRouteRefusalReason.ConfigCollision);
    }

    [Fact]
    public async Task EnrichAsync_ImplementationTask_DoesNotCallTheConsolidationPreparer()
    {
        var setup = new Setup();

        var result = Enriched(await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None));

        setup.Infra.CapturedRequest.Should().NotBeNull(
            "DispatchInfrastructure.PrepareDispatchCoreAsync must be called for implementation tasks");
        result.TaskType.Should().Be(WorkItemTaskType.Implementation);
        setup.Preparer.Invocations.Should().BeEmpty();
    }

    // ── BrainProviderConfigId forwarding (issue #2618) ───────────────────────────

    [Theory]
    [InlineData(null, "brain-prov-42", "brain-prov-42")]
    [InlineData(null, null, null)]
    [InlineData("stale-brain", "fresh-brain", "fresh-brain")]
    public async Task EnrichAsync_ConsolidationTask_TakesTheBrainProviderFromThePreparation(
        string? stored, string? prepared, string? expected)
    {
        // The preparation result is authoritative: a stale or missing stored value is overwritten.
        var identity = MakeConsolidationIdentity() with { BrainProviderConfigId = stored };

        var result = Enriched(await ConsolidationSetup(MakeConsolidationPreparationResult(brainProviderConfigId: prepared)).Build()
            .EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.BrainProviderConfigId.Should().Be(expected);
    }

    // ── Spec 061 DD6: the claim hands the same-image fallback to the agent ─────────

    private const string ClaudeFallbackTemplate = "dotnet,claude";

    private static readonly JobTemplateStore ClaudeFallbackJobTemplates =
        AgentRoutingTestData.JobTemplates((ClaudeFallbackTemplate, JobTemplateProviderType.Claude));

    private static readonly AgentRouteSnapshot ClaudeFallbackRoute = new(
        "claude-sub", "claude-sub", JobTemplateProviderType.Claude, "sonnet", "high", AgentRouteSource.GlobalDefault,
        InRunFallback: new AgentRouteSnapshot("claude-key", "claude-key", JobTemplateProviderType.Claude,
            "claude-haiku-5-5", "low", AgentRouteSource.GlobalDefault));

    private static IReadOnlyList<AgentProfile> ClaudeFallbackProfiles() =>
    [
        AgentRoutingTestData.Profile("claude-sub", ClaudeFallbackTemplate, "Claude sub",
            new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.Subscription }),
        AgentRoutingTestData.Profile("claude-key", ClaudeFallbackTemplate, "Claude key",
            new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey }),
    ];

    private static JobDistributionRequest ClaudeFallbackIdentity(AgentRouteSnapshot? route = null) =>
        MakeIdentity() with
        {
            AgentSelector = ClaudeFallbackTemplate,
            ResolvedProfileId = "claude-sub",
            Route = route ?? ClaudeFallbackRoute,
        };

    private static Setup ClaudeFallbackSetup(IReadOnlyList<AgentProfile>? profiles = null) => new()
    {
        Profiles = profiles ?? ClaudeFallbackProfiles(),
        JobTemplates = ClaudeFallbackJobTemplates,
    };

    private static Setup ClaudeFallbackConsolidationSetup()
    {
        var preparer = new Mock<IConsolidationJobPreparationService>();
        preparer.Setup(s => s.PrepareAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<TemplateId?>(), It.IsAny<QueuedConnections>(), It.IsAny<ProviderConfig?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeConsolidationPreparationResult());
        return new Setup
        {
            Infra = new((_, _) => throw new InvalidOperationException(
                "DispatchInfrastructure.PrepareDispatchCoreAsync must not be called for consolidation tasks.")),
            Preparer = preparer,
            Profiles = ClaudeFallbackProfiles(),
            JobTemplates = ClaudeFallbackJobTemplates,
        };
    }

    private static void AssertClaudeFallbackSent(JobDistributionRequest result)
    {
        result.FallbackAgentConfig.Should().NotBeNull();
        result.FallbackAgentConfig!.Id.Should().Be("claude-key");
        result.FallbackAgentConfig.Kind.Should().Be(ProviderKind.Agent);
        result.FallbackAgentConfig.Settings.Should()
            .Contain(ProviderSettingKeys.Model, "claude-haiku-5-5")
            .And.Contain(ProviderSettingKeys.Effort, "low")
            .And.Contain(ProviderSettingKeys.AuthMode, ClaudeCodeAuthModes.ApiKey);
        result.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        result.ProviderConfigs.Should().NotContain(c => c.Id == "claude-key");
    }

    [Fact]
    public async Task EnrichAsync_RouteWithAnInRunFallback_SendsTheFallbacksConfigAndCredential_Spec061Req4_1()
    {
        var result = Enriched(await ClaudeFallbackSetup().Build()
            .EnrichAsync(ClaudeFallbackIdentity(), MakeProject(), CancellationToken.None));

        AssertClaudeFallbackSent(result);
    }

    [Fact]
    public async Task EnrichAsync_RouteWithoutAnInRunFallback_SendsNone_Spec061Req4_1()
    {
        var identity = ClaudeFallbackIdentity(ClaudeFallbackRoute with { InRunFallback = null });

        var result = Enriched(await ClaudeFallbackSetup().Build()
            .EnrichAsync(identity, MakeProject(), CancellationToken.None));

        result.FallbackAgentConfig.Should().BeNull();
        result.FallbackCredential.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_TheFallbackProfileIsGone_SendsNone_AndTheClaimSucceeds_Spec061DD6()
    {
        var profiles = ClaudeFallbackProfiles();
        var setup = ClaudeFallbackSetup([profiles[0]]);

        var result = Enriched(await setup.Build()
            .EnrichAsync(ClaudeFallbackIdentity(), MakeProject(), CancellationToken.None));

        result.AgentProviderConfigId.Should().Be("claude-sub");
        result.FallbackAgentConfig.Should().BeNull();
        result.FallbackCredential.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_TheFallbackMovedToAnotherTemplate_SendsNone_Spec061DD6()
    {
        var profiles = ClaudeFallbackProfiles();
        var setup = ClaudeFallbackSetup([profiles[0], profiles[1] with { JobTemplate = "dotnet,opencode" }]);

        var result = Enriched(await setup.Build()
            .EnrichAsync(ClaudeFallbackIdentity(), MakeProject(), CancellationToken.None));

        result.AgentProviderConfigId.Should().Be("claude-sub");
        result.FallbackAgentConfig.Should().BeNull();
        result.FallbackCredential.Should().BeNull();
    }

    [Fact]
    public async Task EnrichAsync_ConsolidationRouteWithAnInRunFallback_SendsTheFallback_Spec061Req4_1()
    {
        var identity = MakeConsolidationIdentity() with
        {
            AgentSelector = ClaudeFallbackTemplate,
            ResolvedProfileId = "claude-sub",
            Route = ClaudeFallbackRoute,
        };

        var result = Enriched(await ClaudeFallbackConsolidationSetup().Build()
            .EnrichAsync(identity, MakeProject(), CancellationToken.None));

        AssertClaudeFallbackSent(result);
    }

    // ── Repository token scope ───────────────────────────────────────────────────────

    [Fact]
    public async Task EnrichAsync_ImplementationRun_ShouldVendARepositoryTokenThatCanPush()
    {
        var setup = new Setup();

        await setup.Build().EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        setup.Infra.CapturedRequest!.RepoTokenScope.Should().Be(RepositoryTokenScope.Push,
            "an implementation run pushes its branch and opens its pull request");
    }

    [Fact]
    public async Task EnrichAsync_ReviewRun_ShouldVendARepositoryTokenThatOnlyReadsAndReviews()
    {
        var identity = MakeIdentity() with
        {
            IssueIdentifier = new IssueIdentifier("5"),
            IssueProviderConfigId = "repo-prov-1",
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "5", Title = "Add pagination", Description = "", Labels = [] },
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = "https://github.com/org/repo/pull/5",
                BranchName = "feature/pages",
                IsDraft = false,
                Number = 5
            }
        };
        var setup = new Setup();

        await setup.Build().EnrichAsync(identity, MakeProject(), CancellationToken.None);

        setup.Infra.CapturedRequest!.RepoTokenScope.Should().Be(RepositoryTokenScope.Review,
            "a review posts its review on the pull request and never pushes");
    }

    [Fact]
    public async Task EnrichAsync_DecompositionRun_ShouldVendARepositoryTokenThatOnlyReads()
    {
        var project = MakeProject() with { EpicIssueProviderId = "issue-epics" };
        var setup = new Setup();
        setup.Infra.ProjectEpicContext = ShopProjectContext();

        await setup.Build().EnrichAsync(EpicIdentity("issue-epics"), project, CancellationToken.None);

        setup.Infra.CapturedRequest!.RepoTokenScope.Should().Be(RepositoryTokenScope.Read,
            "a decomposition only clones; its plan and sub-issues go through the hub");
    }
}

/// <summary>
/// An OperationCanceledException from enrichment propagates without an Error log (issue #2575, Fix A), and any other
/// exception is logged at Error and propagates, so the caller answers 503.
/// </summary>
public sealed class AssignmentEnricherOceCancellationTests
{
    /// <summary>Throws a supplied exception from PrepareDispatchCoreAsync to simulate a downstream failure.</summary>
    private sealed class ThrowingDispatchInfrastructure : DispatchInfrastructure
    {
        private readonly Exception _toThrow;

        public ThrowingDispatchInfrastructure(Exception toThrow) : base()
        {
            _toThrow = toThrow;
        }

        internal override Task<(IReadOnlyList<QualityGateConfiguration> QualityGates,
            IReadOnlyList<ReviewerConfiguration> Reviewers,
            DispatchInfrastructure.IssueContextResult IssueContext,
            IReadOnlyList<ProviderConfig> ProviderConfigs,
            PipelineConfiguration Config,
            bool ForceRefresh,
            string? StalenessSignal,
            int RefreshCount)?> PrepareDispatchCoreAsync(DispatchCoreRequest request, CancellationToken ct)
            => throw _toThrow;
    }

    private static JobDistributionRequest MakeIdentity() => new()
    {
        IssueIdentifier = new IssueIdentifier("owner/repo#42"),
        IssueProviderConfigId = "issue-prov-1",
        RepoProviderConfigId = "repo-prov-1",
        InitiatedBy = "test",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = AgentRoutingTestData.DefaultJobTemplate,
        Route = new AgentRouteSnapshot("profile-1", "Test Profile", JobTemplateProviderType.Kiro, "auto", "auto", AgentRouteSource.GlobalDefault),
        TimeoutSeconds = 3600,
    };

    private static PipelineProject MakeProject() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = "Test Project",
    };

    private static AssignmentEnricher MakeEnricherWithThrowingInfra(Exception toThrow, Mock<Serilog.ILogger> mockLogger)
    {
        var profileStoreMock = new Mock<IAgentProfileStore>();
        profileStoreMock
            .Setup(s => s.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile("profile-1", displayName: "Test Profile")]);

        var noopProjectStore = new Mock<IProjectStore>();
        noopProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        noopProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return new AssignmentEnricher(
            new ThrowingDispatchInfrastructure(toThrow), profileStoreMock.Object, new Mock<IConsolidationJobPreparationService>().Object,
            noopProjectStore.Object, new ConsolidationTemplateResolver(noopProjectStore.Object),
            AgentRoutingTestData.JobTemplates(), mockLogger.Object);
    }

    private static Mock<Serilog.ILogger> MockLogger()
    {
        var mockLogger = new Mock<Serilog.ILogger>();
        // Serilog calls ForContext internally; return the same mock logger
        mockLogger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>()))
            .Returns(mockLogger.Object);
        mockLogger.Setup(l => l.ForContext<It.IsAnyType>()).Returns(mockLogger.Object);
        return mockLogger;
    }

    [Fact]
    public async Task EnrichAsync_WhenEnrichCoreThrowsOce_DoesNotLogError()
    {
        var mockLogger = MockLogger();
        var enricher = MakeEnricherWithThrowingInfra(new OperationCanceledException(), mockLogger);

        var act = () => enricher.EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>(
            "the OCE must propagate from EnrichAsync — the `when (ex is not OCE)` guard must not catch it");

        mockLogger.Verify(
            l => l.Error(It.IsAny<string>(), It.IsAny<IssueIdentifier>()),
            Times.Never,
            "a client cancellation must not be recorded as a dispatch failure");
    }

    [Fact]
    public async Task EnrichAsync_WhenNoPersonApprovedTheIssueAsItIs_ShouldRefuseTheClaimWithTheReason()
    {
        var enricher = MakeEnricherWithThrowingInfra(new IssueNotAcceptedException("read it again"), MockLogger());

        var result = await enricher.EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);

        result.Should().Be(new EnrichmentResult.Refused(AgentRouteRefusalReason.IssueNotAccepted, "read it again"));
    }

    [Fact]
    public async Task EnrichAsync_WhenEnrichCoreThrowsNonOce_LogsError()
    {
        var mockLogger = MockLogger();
        var enricher = MakeEnricherWithThrowingInfra(new InvalidOperationException("simulated DB timeout"), mockLogger);

        var act = () => enricher.EnrichAsync(MakeIdentity(), MakeProject(), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();

        mockLogger.Verify(
            l => l.Error(It.IsAny<string>(), It.IsAny<IssueIdentifier>()),
            Times.Once,
            "a non-OCE exception must still trigger the Error log in EnrichAsync");
    }
}
