using AwesomeAssertions;
using Moq;
using CodingAgent.Api.Client;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Verifies that <see cref="DispatchInfrastructure"/> correctly aggregates shared
/// dispatch dependencies, reducing constructor bloat in AgentJobDispatcher (11→8 deps)
/// and DispatchOrchestrationService (7→4 deps).
/// </summary>
public class DispatchInfrastructureTests
{
    private readonly Mock<ITokenVendingService> _mockTokenVending = new();
    private readonly Mock<IProviderFactory> _mockProviderFactory = new();
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<IConfigurationStore> _mockConfigStore = new();

    private DispatchInfrastructure CreateInfrastructure()
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(),
            new ReviewerResolver(),
            _mockConfigStore.Object);

        return new DispatchInfrastructure(
            _mockTokenVending.Object,
            _mockProviderFactory.Object,
            _mockLabelService.Object,
            resolution);
    }

    // ── Construction ──

    [Fact]
    public void Constructor_NullTokenVending_Throws()
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(), new ReviewerResolver(),
            _mockConfigStore.Object);

        var act = () => new DispatchInfrastructure(
            null!, _mockProviderFactory.Object, _mockLabelService.Object, resolution);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullProviderFactory_Throws()
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(), new ReviewerResolver(),
            _mockConfigStore.Object);

        var act = () => new DispatchInfrastructure(
            _mockTokenVending.Object, null!, _mockLabelService.Object, resolution);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullLabelService_Throws()
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(), new ReviewerResolver(),
            _mockConfigStore.Object);

        var act = () => new DispatchInfrastructure(
            _mockTokenVending.Object, _mockProviderFactory.Object, null!, resolution);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_NullResolution_Throws()
    {
        var act = () => new DispatchInfrastructure(
            _mockTokenVending.Object, _mockProviderFactory.Object, _mockLabelService.Object, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    // ── Property Access ──

    [Fact]
    public void Properties_ExposeInjectedDependencies()
    {
        var infra = CreateInfrastructure();

        infra.TokenVending.Should().BeSameAs(_mockTokenVending.Object);
        infra.ProviderFactory.Should().BeSameAs(_mockProviderFactory.Object);
        infra.LabelService.Should().BeSameAs(_mockLabelService.Object);
        infra.Resolution.Should().NotBeNull();
    }

    // ── ConfigStore convenience accessor ──

    [Fact]
    public void ConfigStore_DelegatesToResolution()
    {
        var infra = CreateInfrastructure();

        // DispatchResolutionService.ConfigStore is the same store passed in
        infra.Resolution.ConfigStore.Should().BeSameAs(_mockConfigStore.Object);
    }

    // TODO: Add dedicated unit tests for PrepareAndResolveConfigAsync and BuildSyntheticIssueContext
    // (extracted from AgentJobDispatcher.Execution.cs in #1733). PrepareAndResolveConfigAsync
    // orchestrates PrepareProviderConfigsAsync → PipelineConfigurationResolver.ResolveAsync and
    // should be tested for: provider config build failure, pipeline config load failure, template
    // load failure, and successful resolution. BuildSyntheticIssueContext should be tested for
    // null description coalescing and IssueDescriptionParser.Parse interaction.

    // ── BuildSyntheticIssueContext ─────────────────────────────────────────

    [Fact]
    public void BuildSyntheticIssueContext_NullDescription_DescriptionIsEmpty()
    {
        var (issueDetail, _) = DispatchInfrastructure.BuildSyntheticIssueContext(
            identifier: "owner/repo#1",
            title: "Some Title",
            description: null);

        issueDetail.Description.Should().Be(string.Empty);
    }

    [Fact]
    public void BuildSyntheticIssueContext_NullDescription_LabelsIsEmpty()
    {
        var (issueDetail, _) = DispatchInfrastructure.BuildSyntheticIssueContext(
            identifier: "owner/repo#1",
            title: "Some Title",
            description: null);

        issueDetail.Labels.Should().BeEmpty();
    }

    [Fact]
    public void BuildSyntheticIssueContext_NonNullDescription_PassesThroughDescription()
    {
        const string desc = "This is the description.";

        var (issueDetail, _) = DispatchInfrastructure.BuildSyntheticIssueContext(
            identifier: "owner/repo#2",
            title: "Another Title",
            description: desc);

        issueDetail.Description.Should().Be(desc);
        issueDetail.Labels.Should().BeEmpty();
    }

    [Fact]
    public void BuildSyntheticIssueContext_EmptyStringDescription_DescriptionIsEmpty()
    {
        var (issueDetail, _) = DispatchInfrastructure.BuildSyntheticIssueContext(
            identifier: "owner/repo#3",
            title: "Title",
            description: string.Empty);

        // Empty string is NOT coalesced — null-coalescing only applies to null
        issueDetail.Description.Should().Be(string.Empty);
    }

    // ── The author-verified flag survives the rebuilds ──

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildIssueContext_KeepsIsAuthorVerified(bool isAuthorVerified)
    {
        var issueConfig = new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "Test", DisplayName = "IP" };
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync("ip-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var provider = new Mock<IIssueProvider>();
        provider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                Identifier = "org/repo#1",
                Title = "T",
                Description = "See ![shot](https://example.com/shot.png)",
                Labels = ["bug"],
                Url = "https://example.com/issues/1",
                CreatedAt = new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc),
                IsAuthorVerified = isAuthorVerified
            });
        provider.Setup(p => p.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<IssueComment>)[]);
        provider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(provider.Object);

        var result = await CreateInfrastructure().BuildIssueContextAsync(
            new IssueIdentifier("org/repo#1"), new ProviderConfigId("ip-1"), CancellationToken.None);

        result.Should().NotBeNull();
        result!.IssueDetail.IsAuthorVerified.Should().Be(isAuthorVerified, "the rebuild that adds the images keeps the flag");
        result.IssueDetail.Url.Should().Be("https://example.com/issues/1");
        result.IssueDetail.Images.Should().NotBeEmpty("the rebuild ran with the image found in the body");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildPullRequestContext_KeepsIsAuthorVerified(bool isAuthorVerified)
    {
        var pullRequest = new IssueDetail
        {
            Identifier = "42",
            Title = "My PR",
            Description = "Adds the thing",
            Labels = [],
            Url = "https://example.com/pull/42",
            IsAuthorVerified = isAuthorVerified
        };

        var result = CreateInfrastructure().BuildPullRequestContext(pullRequest);

        result.IssueDetail.IsAuthorVerified.Should().Be(isAuthorVerified, "the copy of the pull request subject keeps the flag");
        result.IssueDetail.Identifier.Should().Be("42");
        result.IssueDetail.Url.Should().Be("https://example.com/pull/42");
    }

    [Fact]
    public void BuildPullRequestContext_UnverifiedAuthor_ParsesNormalizedBodyAndKeepsRawDescription()
    {
        const string body = "## Acceptance Criteria\n- [ ] Real\n<!--\n- [ ] Hidden\n-->";
        var pullRequest = new IssueDetail
        {
            Identifier = "42",
            Title = "My PR",
            Description = body,
            Labels = [],
            IsAuthorVerified = false
        };

        var result = CreateInfrastructure().BuildPullRequestContext(pullRequest);

        result.ParsedIssue.AcceptanceCriteria.Should().Equal("Real");
        result.IssueDetail.Description.Should().Be(body);
    }

    [Fact]
    public void BuildPullRequestContext_VerifiedAuthor_ParsesRawBody()
    {
        var pullRequest = new IssueDetail
        {
            Identifier = "42",
            Title = "My PR",
            Description = "## Acceptance Criteria\n- [ ] Real <!-- note -->",
            Labels = [],
            IsAuthorVerified = true
        };

        var result = CreateInfrastructure().BuildPullRequestContext(pullRequest);

        result.ParsedIssue.AcceptanceCriteria.Should().Equal("Real <!-- note -->");
    }
}

// ── Staleness detection tests (1F-001) ────────────────────────────────────────

public class DispatchInfrastructureStalenessTests
{
    private readonly Mock<ITokenVendingService> _mockTokenVending = new();
    private readonly Mock<IProviderFactory> _mockProviderFactory = new();
    private readonly Mock<ILabelService> _mockLabelService = new();
    private readonly Mock<IConfigurationStore> _mockConfigStore = new();
    private readonly Mock<IPipelineApiWorkItemClient> _mockWorkItemClient = new();

    private DispatchInfrastructure CreateInfrastructure(bool includeWorkItemClient = false)
    {
        var resolution = new DispatchResolutionService(
            new QualityGateResolver(), new ReviewerResolver(),
            _mockConfigStore.Object);

        return new DispatchInfrastructure(
            _mockTokenVending.Object,
            _mockProviderFactory.Object,
            _mockLabelService.Object,
            resolution,
            includeWorkItemClient ? _mockWorkItemClient.Object : null);
    }

    private static DispatchInfrastructure.IssueContextResult MakeContextWithAnalysis(
        IReadOnlyList<IssueComment>? comments = null)
    {
        var analysisComment = new IssueComment
        {
            Id = "c1",
            Body = $"{CommentMarkers.AnalysisHeader}\nsome analysis",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-1)
        };

        return new DispatchInfrastructure.IssueContextResult(
            new IssueDetail { IsAuthorVerified = true, Identifier = "org/repo#1", Title = "T", Description = "", Labels = [] },
            new ParsedIssue { AcceptanceCriteria = [], RequirementsSection = "" },
            comments ?? [analysisComment],
            ExistingAnalysis: analysisComment.Body,
            ForceRefreshAnalysis: false,
            StalenessSignal: null,
            RefreshCount: 0);
    }

    private static ProviderConfig MakeRepoConfig(string id) => new()
    {
        Id = id,
        Kind = ProviderKind.Repository,
        ProviderType = "Test",
        DisplayName = "Test Provider"
    };

    private static IssueComment MakeComment(string id, string body, int hoursAgo, bool? isVerified) => new()
    {
        Id = id,
        Body = body,
        Author = "someone",
        CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo),
        IsVerified = isVerified
    };

    private static IssueComment MakeAnalysisComment(bool? isVerified, int hoursAgo = 2) =>
        MakeComment("a1", $"{CommentMarkers.AnalysisHeader}\nsome analysis", hoursAgo, isVerified);

    private Task<(string? ExistingAnalysis, bool ForceRefresh, string? StalenessSignal)> DetectStalenessAsync(
        IReadOnlyList<IssueComment> comments, bool includeWorkItemClient = false) =>
        CreateInfrastructure(includeWorkItemClient).DetectAnalysisStalenessAsync(
            comments, new IssueIdentifier("org/repo#1"), new ProviderConfigId("ip-1"), CancellationToken.None);

    // ── CheckCommitCountStalenessAsync ────────────────────────────────────

    [Fact]
    public async Task CheckCommitCountStaleness_NoRepoConfig_ReturnsFalse()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis();

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("missing"), [], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task CheckCommitCountStaleness_ProviderNotAnalytics_ReturnsFalse()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis();
        var repoConfig = MakeRepoConfig("rp-1");

        var nonAnalyticsProvider = new Mock<IRepositoryProvider>();
        nonAnalyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(nonAnalyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task CheckCommitCountStaleness_NoAnalysisComment_ReturnsFalse()
    {
        var infra = CreateInfrastructure();
        var contextNoAnalysis = MakeContextWithAnalysis(comments: [
            new IssueComment { Id = "c1", Body = "regular comment", Author = "user", CreatedAt = DateTime.UtcNow }
        ]);
        var repoConfig = MakeRepoConfig("rp-1");

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            contextNoAnalysis, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task CheckCommitCountStaleness_CommitsBelowThreshold_ReturnsFalse()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis();
        var repoConfig = MakeRepoConfig("rp-1");

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task CheckCommitCountStaleness_CommitsAtThreshold_ReturnsForceRefresh()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis();
        var repoConfig = MakeRepoConfig("rp-1");

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(30);
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeTrue();
        signal.Should().Be("commit_threshold");
    }

    [Fact]
    public async Task CheckCommitCountStaleness_ProviderThrows_ReturnsFalseNonFatal()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis();
        var repoConfig = MakeRepoConfig("rp-1");

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider error"));
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse("provider failure is non-fatal");
        signal.Should().BeNull();
    }

    [Fact]
    public async Task CheckCommitCountStaleness_OnlyUnverifiedAnalysisComment_ReturnsFalse()
    {
        var infra = CreateInfrastructure();
        var context = MakeContextWithAnalysis(comments: [MakeAnalysisComment(isVerified: false)]);
        var repoConfig = MakeRepoConfig("rp-1");

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(100);
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        var (forceRefresh, signal) = await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<Serilog.ILogger>().Object, CancellationToken.None);

        forceRefresh.Should().BeFalse("a comment by someone outside the repository is not an analysis to measure commits from");
        signal.Should().BeNull();
        analyticsProvider.Verify(
            p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── DetectAnalysisStalenessAsync — markers count only on verified comments ──

    [Fact]
    public async Task DetectAnalysisStaleness_UnverifiedAnalysisComment_ReturnsNoExistingAnalysis()
    {
        _mockWorkItemClient.Setup(c => c.GetStalenessAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemStalenessResult { HasAgentErrorSince = true, LastSuccessfulCompletion = null });

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync(
            [MakeAnalysisComment(isVerified: false)], includeWorkItemClient: true);

        existingAnalysis.Should().BeNull();
        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
        _mockWorkItemClient.Verify(c => c.GetStalenessAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DetectAnalysisStaleness_VerifiedAnalysisComment_ReturnsItsBody()
    {
        var analysis = MakeAnalysisComment(isVerified: true);

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task DetectAnalysisStaleness_UnverifiedGateRejection_DoesNotForceRefresh()
    {
        var analysis = MakeAnalysisComment(isVerified: true, hoursAgo: 2);
        var gate = MakeComment("g1", $"{CommentMarkers.GateRejection}\nrejected", hoursAgo: 1, isVerified: false);

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, gate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeFalse();
        signal.Should().NotBe("gate_rejection");
        signal.Should().BeNull();
    }

    [Fact]
    public async Task DetectAnalysisStaleness_UnverifiedGateWontDo_DoesNotForceRefresh()
    {
        var analysis = MakeAnalysisComment(isVerified: true, hoursAgo: 2);
        var gate = MakeComment("g1", $"{CommentMarkers.GateWontDo}\nwon't do", hoursAgo: 1, isVerified: false);

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, gate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeFalse();
        signal.Should().NotBe("gate_wont_do");
        signal.Should().BeNull();
    }

    // ── BuildIssueContextAsync — agent-error staleness path ──────────────

    // TODO: DetectAnalysisStalenessAsync is never called directly — all staleness-branch coverage
    // goes through BuildIssueContextAsync. A regression in the extracted method's parameter wiring
    // (e.g. wrong comment list or identifiers passed) would not be caught by a targeted test.
    // Consider adding direct tests for DetectAnalysisStalenessAsync mirroring CheckCommitCountStalenessAsync tests.

    // TODO: The gate_rejection and gate_wont_do branches of DetectAnalysisStalenessAsync are only
    // covered via IssueContextBuilderTests (CodingAgent.Web.UnitTests). Add tests here that exercise
    // those two staleness signals so a breakage in the pipeline-unit test suite surface is visible
    // without depending on the web test project.

    [Fact]
    // TODO: Add a test verifying that _workItemClient.GetStalenessAsync is NOT called when
    // forceRefreshAnalysis is already true (e.g. from a gate_rejection signal). The production code
    // guards this with `if (!forceRefreshAnalysis && ...)`, but there is no test confirming the
    // short-circuit when both a gate signal and HasAgentErrorSince=true are present simultaneously.
    public async Task BuildIssueContext_WithWorkItemClient_AgentErrorSince_SetsForceRefresh()
    {
        var issueConfig = new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "Test", DisplayName = "IP" };
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync("ip-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var analysisComment = new IssueComment
        {
            Id = "c1",
            Body = $"{CommentMarkers.AnalysisHeader}\ncontent",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-2)
        };

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { IsAuthorVerified = true, Identifier = "org/repo#1", Title = "T", Description = "", Labels = [] });
        mockIssueProvider.Setup(p => p.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<IssueComment>)[analysisComment]);
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        _mockWorkItemClient.Setup(c => c.GetStalenessAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemStalenessResult { HasAgentErrorSince = true, LastSuccessfulCompletion = null });

        var infra = CreateInfrastructure(includeWorkItemClient: true);

        var result = await infra.BuildIssueContextAsync(
            new IssueIdentifier("org/repo#1"), new ProviderConfigId("ip-1"), CancellationToken.None);

        result.Should().NotBeNull();
        result!.ForceRefreshAnalysis.Should().BeTrue("agent errored since last analysis");
        result.StalenessSignal.Should().Be("agent_error_since");
    }

    // ── AnalysisCommentTime marker staleness ─────────────────────────────

    [Fact]
    public async Task DetectAnalysisStaleness_GateRejectionOlderThanRefreshedAnalysis_DoesNotForceRefresh()
    {
        var analysis = MakeComment(
            "a1",
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(DateTime.UtcNow.AddHours(-1))}",
            5,
            true);
        var gate = MakeComment("g1", $"{CommentMarkers.GateRejection}\nrejected", hoursAgo: 3, isVerified: true);

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, gate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task DetectAnalysisStaleness_SecondGateRejectionAfterRefresh_ForcesRefresh()
    {
        var analysis = MakeComment(
            "a1",
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(DateTime.UtcNow.AddHours(-1))}",
            5,
            true);
        var oldGate = MakeComment("g1", $"{CommentMarkers.GateRejection}\nfirst rejection", hoursAgo: 6, isVerified: true);
        var newGate = new IssueComment
        {
            Id = "g2",
            Body = $"{CommentMarkers.GateRejection}\nsecond rejection",
            Author = "someone",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            IsVerified = true
        };

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, oldGate, newGate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeTrue();
        signal.Should().Be("gate_rejection");
    }

    [Fact]
    public async Task DetectAnalysisStaleness_GateWontDoOlderThanRefreshedAnalysis_DoesNotForceRefresh()
    {
        var analysis = MakeComment(
            "a1",
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(DateTime.UtcNow.AddHours(-1))}",
            5,
            true);
        var gate = MakeComment("g1", $"{CommentMarkers.GateWontDo}\nwon't do", hoursAgo: 3, isVerified: true);

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, gate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
    }

    [Fact]
    public async Task DetectAnalysisStaleness_SecondGateWontDoAfterRefresh_ForcesRefresh()
    {
        var analysis = MakeComment(
            "a1",
            $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(DateTime.UtcNow.AddHours(-1))}",
            5,
            true);
        var oldGate = MakeComment("g1", $"{CommentMarkers.GateWontDo}\nfirst won't do", hoursAgo: 6, isVerified: true);
        var newGate = new IssueComment
        {
            Id = "g2",
            Body = $"{CommentMarkers.GateWontDo}\nsecond won't do",
            Author = "someone",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            IsVerified = true
        };

        var (existingAnalysis, forceRefresh, signal) = await DetectStalenessAsync([analysis, oldGate, newGate]);

        existingAnalysis.Should().Be(analysis.Body);
        forceRefresh.Should().BeTrue();
        signal.Should().Be("gate_wont_do");
    }

    [Fact]
    public async Task CheckCommitCountStaleness_UsesTheAnalysisMarkerTime()
    {
        var infra = CreateInfrastructure();
        var markerTime = TruncateToSecond(DateTime.UtcNow.AddHours(-1));
        var comment = new IssueComment
        {
            Id = "c1",
            Body = $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            Author = "bot",
            CreatedAt = markerTime.AddHours(-1),
            IsVerified = true
        };
        var context = MakeContextWithAnalysis([comment]);
        var repoConfig = MakeRepoConfig("rp-1");
        DateTimeOffset? capturedSince = null;

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<DateTimeOffset, CancellationToken>((since, _) => capturedSince = since)
            .ReturnsAsync(5);
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(repoConfig)).Returns(analyticsProvider.Object);

        await infra.CheckCommitCountStalenessAsync(
            context, new ProviderConfigId("rp-1"), [repoConfig], 30,
            new Mock<ILogger>().Object, CancellationToken.None);

        capturedSince.Should().NotBeNull();
        capturedSince!.Value.Should().BeCloseTo(new DateTimeOffset(markerTime), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DetectAnalysisStaleness_UsesAnalysisMarkerTimeForAgentError()
    {
        var markerTime = TruncateToSecond(DateTime.UtcNow.AddHours(-1));
        var analysis = new IssueComment
        {
            Id = "a1",
            Body = $"{CommentMarkers.AnalysisHeader}\nsome analysis\n{AnalysisCommentTime.Marker(markerTime)}",
            Author = "bot",
            CreatedAt = markerTime.AddHours(-4),
            IsVerified = true
        };
        DateTimeOffset? capturedSince = null;
        _mockWorkItemClient.Setup(c => c.GetStalenessAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, ProviderConfigId, DateTimeOffset, CancellationToken>((_, _, since, _) => capturedSince = since)
            .ReturnsAsync(new WorkItemStalenessResult { HasAgentErrorSince = false, LastSuccessfulCompletion = null });

        var (_, forceRefresh, signal) = await DetectStalenessAsync([analysis], includeWorkItemClient: true);

        forceRefresh.Should().BeFalse();
        signal.Should().BeNull();
        capturedSince.Should().NotBeNull();
        capturedSince!.Value.Should().BeCloseTo(new DateTimeOffset(markerTime), TimeSpan.FromSeconds(1));
    }

    private static DateTime TruncateToSecond(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Kind);

    [Fact]
    public async Task BuildIssueContext_WithWorkItemClient_NoAgentError_DoesNotForceRefresh()
    {
        var issueConfig = new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "Test", DisplayName = "IP" };
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync("ip-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var analysisComment = new IssueComment
        {
            Id = "c1",
            Body = $"{CommentMarkers.AnalysisHeader}\ncontent",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-2)
        };

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { IsAuthorVerified = true, Identifier = "org/repo#1", Title = "T", Description = "", Labels = [] });
        mockIssueProvider.Setup(p => p.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<IssueComment>)[analysisComment]);
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        _mockWorkItemClient.Setup(c => c.GetStalenessAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkItemStalenessResult { HasAgentErrorSince = false, LastSuccessfulCompletion = null });

        var infra = CreateInfrastructure(includeWorkItemClient: true);

        var result = await infra.BuildIssueContextAsync(
            new IssueIdentifier("org/repo#1"), new ProviderConfigId("ip-1"), CancellationToken.None);

        result.Should().NotBeNull();
        result!.ForceRefreshAnalysis.Should().BeFalse();
        result.StalenessSignal.Should().BeNull();
    }

    // ── PrepareDispatchCoreAsync — which configs the commit-count check gets ──

    [Fact]
    public async Task PrepareDispatchCore_CommitCountCheck_GetsTheConfigWithTheAppKey_AndTheAgentDoesNot()
    {
        var rawRepo = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = "Test",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.PrivateKeyBase64] = "key" }
        };
        var vendedRepo = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = "Test",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Token] = "token" }
        };
        var issueConfig = new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "Test", DisplayName = "IP" };

        _mockConfigStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());
        _mockConfigStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig>)[rawRepo]);
        _mockConfigStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { AnalysisCommitThreshold = 30 });
        _mockConfigStore.Setup(s => s.GetProviderConfigByIdAsync("ip-1", ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issueConfig);

        var analysisComment = new IssueComment
        {
            Id = "c1",
            Body = $"{CommentMarkers.AnalysisHeader}\ncontent",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-2)
        };

        var mockIssueProvider = new Mock<IIssueProvider>();
        mockIssueProvider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail { IsAuthorVerified = true, Identifier = "org/repo#1", Title = "T", Description = "", Labels = [] });
        mockIssueProvider.Setup(p => p.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<IssueComment>)[analysisComment]);
        mockIssueProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _mockProviderFactory.Setup(f => f.CreateIssueProvider(issueConfig)).Returns(mockIssueProvider.Object);

        _mockTokenVending.Setup(t => t.PrepareAgentConfigsAsync(
                It.IsAny<IReadOnlyList<ProviderConfig>>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlySet<string>?>()))
            .ReturnsAsync((IReadOnlyList<ProviderConfig>)[vendedRepo]);

        var analyticsProvider = new Mock<IRepositoryProvider>();
        analyticsProvider.Setup(p => p.GetCommitCountSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(30);
        analyticsProvider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);

        // As the real factory: no App private key, no provider. Moq uses the last matching setup.
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Throws(new ArgumentException("missing required settings: privateKeyBase64"));
        _mockProviderFactory.Setup(f => f.CreateRepositoryProvider(
                It.Is<ProviderConfig>(c => c.Settings.ContainsKey(ProviderSettingKeys.PrivateKeyBase64))))
            .Returns(analyticsProvider.Object);

        var result = await CreateInfrastructure().PrepareDispatchCoreAsync(
            new DispatchCoreRequest(
                StackLabels: null,
                IssueIdentifier: new IssueIdentifier("org/repo#1"),
                IssueProviderId: new ProviderConfigId("ip-1"),
                RepoProviderId: new ProviderConfigId("rp-1"),
                AgentConfig: null,
                BrainProviderId: null,
                PipelineProviderId: null,
                Project: new PipelineProject { Id = "p-1", Name = "Project" },
                Logger: new Mock<ILogger>().Object),
            CancellationToken.None);

        result.Should().NotBeNull();
        result!.Value.ForceRefresh.Should().BeTrue("30 commits reach the threshold of 30");
        result.Value.StalenessSignal.Should().Be("commit_threshold");
        result.Value.ProviderConfigs.Should().ContainSingle()
            .Which.Settings.Should().NotContainKey(ProviderSettingKeys.PrivateKeyBase64);
    }
}

