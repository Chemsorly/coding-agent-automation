using AwesomeAssertions;
using CodingAgent.Api;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Triage;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Moq;

namespace CodingAgent.Api.IntegrationTests.Triage;

/// <summary>
/// The enricher's triage branch: the project-wide repository list, an operator triage's report in place of a
/// tracker issue, the newest comments, and the triage context.
/// </summary>
public sealed class AssignmentEnricherTriageTests
{
    private sealed class StubInfrastructure : DispatchInfrastructure
    {
        public DispatchCoreRequest? Captured { get; private set; }
        public DecompositionProjectContext? ProjectContext { get; set; } = new()
        {
            ProjectName = "Shop",
            Repositories =
            [
                new RepositoryTarget { TemplateName = "checkout-api", Description = "", RepoProviderId = "rp-api", IssueProviderId = "t-api" },
                new RepositoryTarget { TemplateName = "storefront-web", Description = "", RepoProviderId = "rp-web", IssueProviderId = "t-web" },
            ],
        };

        internal override Task<(IReadOnlyList<QualityGateConfiguration> QualityGates,
            IReadOnlyList<ReviewerConfiguration> Reviewers,
            IssueContextResult IssueContext,
            IReadOnlyList<ProviderConfig> ProviderConfigs,
            PipelineConfiguration Config,
            bool ForceRefresh,
            string? StalenessSignal,
            int RefreshCount)?> PrepareDispatchCoreAsync(DispatchCoreRequest request, CancellationToken ct)
        {
            Captured = request;
            var subject = request.PullRequest ?? new IssueDetail { IsAuthorVerified = true, Identifier = "431", Title = "From tracker", Description = "d", Labels = [] };
            var context = new IssueContextResult(subject, new ParsedIssue { AcceptanceCriteria = [], RequirementsSection = "" }, [], null, false, null, 0);
            return Task.FromResult<(IReadOnlyList<QualityGateConfiguration>, IReadOnlyList<ReviewerConfiguration>, IssueContextResult,
                IReadOnlyList<ProviderConfig>, PipelineConfiguration, bool, string?, int)?>(
                ([], [], context, [], new PipelineConfiguration(), false, null, 0));
        }

        internal override Task<DecompositionProjectContext?> BuildProjectEpicContextAsync(
            PipelineProject project, Serilog.ILogger logger, CancellationToken ct) => Task.FromResult(ProjectContext);
    }

    private static readonly PipelineProject Project = new() { Id = Guid.NewGuid().ToString(), Name = "Shop" };

    private readonly StubInfrastructure _infra = new();
    private readonly Mock<ITriageStore> _store = new();

    private AssignmentEnricher Enricher(ITriageStore? store)
    {
        var profiles = new Mock<IAgentProfileStore>();
        profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile("p1")]);
        var projects = new Mock<IProjectStore>();
        projects.Setup(p => p.LoadAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return new AssignmentEnricher(
            _infra, profiles.Object, Mock.Of<IConsolidationJobPreparationService>(), projects.Object,
            new ConsolidationTemplateResolver(projects.Object),
            AgentRoutingTestData.JobTemplates(), Serilog.Log.Logger, triageStore: store);
    }

    private static JobDistributionRequest Enriched(EnrichmentResult result) =>
        result.Should().BeOfType<EnrichmentResult.Enriched>().Subject.Request;

    private static JobDistributionRequest Identity(string tracker, string identifier, string runId = "run-2") => new()
    {
        IssueIdentifier = identifier,
        IssueProviderConfigId = tracker,
        RepoProviderConfigId = "rp-api",
        InitiatedBy = InitiatedByConstants.Manual,
        TaskType = WorkItemTaskType.Triage,
        RunType = PipelineRunType.Triage,
        AgentSelector = AgentRoutingTestData.DefaultJobTemplate,
        Route = new AgentRouteSnapshot("p1", "p1", JobTemplateProviderType.Kiro, "auto", "auto", AgentRouteSource.GlobalDefault),
        TimeoutSeconds = 1800,
        RunId = runId,
    };

    private static TriageRecord OperatorTriage(params TriageAttempt[] attempts) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = Project.Id,
        Source = TriageSource.Operator,
        Title = "Orders stuck in Pending",
        Request = new TriageRequest { Title = "Orders stuck in Pending", WhatHappened = "Paid but Pending", Expected = "Paid", Environment = "production" },
        RequestedBy = "ben",
        Attempts = attempts,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task OperatorTriage_GetsItsFormAsTheIssue_TheProjectRepositories_AndTheContext()
    {
        var triage = OperatorTriage(
            new TriageAttempt
            {
                WorkItemId = "run-1",
                StartedAt = DateTimeOffset.UtcNow,
                Result = new TriageResult { Verdict = TriageVerdict.Inconclusive, Summary = "No order id in logs" },
            },
            new TriageAttempt
            {
                WorkItemId = "run-2",
                StartedAt = DateTimeOffset.UtcNow,
                Feedback = new TriageFeedback { Text = "The worker logs ref=", Author = "ben", CreatedAt = DateTimeOffset.UtcNow },
            });
        _store.Setup(s => s.GetAsync(triage.Id, It.IsAny<CancellationToken>())).ReturnsAsync(triage);
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), TriageConstants.MaxHistoryContext, triage.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Enricher(_store.Object).EnrichAsync(
            Identity(TriageConstants.ProviderConfigId, TriageConstants.IssueIdentifierFor(triage.Id)), Project, CancellationToken.None);

        var request = Enriched(result);
        _infra.Captured!.PullRequest!.Description.Should().Contain("Paid but Pending").And.Contain("production");
        _infra.Captured.AdditionalRepoProviderIds.Should().BeEquivalentTo("rp-api", "rp-web");
        _infra.Captured.NewestComments.Should().BeTrue();
        request.ProjectContext!.Repositories.Should().HaveCount(2);
        request.TriageContextMarkdown.Should().Contain("No order id in logs").And.Contain("The worker logs ref=");
        request.ProjectReviewers.Should().BeEmpty();
    }

    [Fact]
    public async Task TrackerTriage_ReadsTheTrackerIssue_AndFindsItsTriageByTheIssue()
    {
        _store.Setup(s => s.GetByIssueAsync(new IssueIdentifier("431"), new ProviderConfigId("t-api"), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TriageRecord?)null);
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Enricher(_store.Object).EnrichAsync(Identity("t-api", "431"), Project, CancellationToken.None);

        var request = Enriched(result);
        _infra.Captured!.PullRequest.Should().BeNull("a tracker triage's report comes from the tracker");
        request.TriageContextMarkdown.Should().Contain("None: this is the first attempt.");
        _store.Verify(s => s.GetByIssueAsync(new IssueIdentifier("431"), new ProviderConfigId("t-api"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task TrackerTriage_WithoutAProviderId_LooksUpNoTriage(string? tracker)
    {
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var act = () => Enricher(_store.Object).EnrichAsync(Identity(tracker!, "431"), Project, CancellationToken.None);

        // The claim still fails later, where the dispatch core needs the provider ID. The triage lookup before
        // it is skipped, so the history is still read.
        await act.Should().ThrowAsync<ArgumentException>();
        _store.Verify(s => s.GetByIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrackerTriage_RecordsItsAttemptWhenTheRunIsClaimed()
    {
        // A tracker triage has no record until its first result; the open attempt makes the run visible meanwhile
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Enricher(_store.Object).EnrichAsync(Identity("t-api", "431"), Project, CancellationToken.None);

        _store.Verify(s => s.RecordAttemptStartAsync(It.Is<TriageAttemptStart>(a =>
                a.WorkItemId == "run-2" && a.ProjectId == Project.Id && a.IssueProviderConfigId == "t-api"
                && a.IssueIdentifier == "431" && a.IssueTitle == "From tracker"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OperatorTriage_RecordsNoAttemptStart_ItsAttemptExistsSinceItWasQueued()
    {
        var triage = OperatorTriage(new TriageAttempt { WorkItemId = "run-2", StartedAt = DateTimeOffset.UtcNow });
        _store.Setup(s => s.GetAsync(triage.Id, It.IsAny<CancellationToken>())).ReturnsAsync(triage);
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), triage.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Enricher(_store.Object).EnrichAsync(
            Identity(TriageConstants.ProviderConfigId, TriageConstants.IssueIdentifierFor(triage.Id)), Project, CancellationToken.None);

        _store.Verify(s => s.RecordAttemptStartAsync(It.IsAny<TriageAttemptStart>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TrackerTriageOfAnotherProject_IsNotPassedToTheAgent()
    {
        // Two projects can poll one tracker: the other project's triage history is not this run's to read
        var foreign = OperatorTriage(new TriageAttempt
        {
            WorkItemId = "run-1",
            StartedAt = DateTimeOffset.UtcNow,
            Result = new TriageResult { Verdict = TriageVerdict.CauseFound, Summary = "The other project's secret summary" },
        }) with
        { ProjectId = Guid.NewGuid().ToString(), Source = TriageSource.Issue, IssueProviderConfigId = "t-api", IssueIdentifier = "431" };
        _store.Setup(s => s.GetByIssueAsync(new IssueIdentifier("431"), new ProviderConfigId("t-api"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(foreign);
        _store.Setup(s => s.ListRecentAsync(Project.Id, It.IsAny<DateTimeOffset>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Enricher(_store.Object).EnrichAsync(Identity("t-api", "431"), Project, CancellationToken.None);

        Enriched(result).TriageContextMarkdown.Should().NotContain("The other project's secret summary")
            .And.Contain("None: this is the first attempt.");
        // The other project's record was found: the filter left it out, not a lookup that found nothing
        _store.Verify(s => s.GetByIssueAsync(new IssueIdentifier("431"), new ProviderConfigId("t-api"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OperatorTriageThatNoLongerExists_CannotBeEnriched()
    {
        _store.Setup(s => s.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((TriageRecord?)null);

        var result = await Enricher(_store.Object).EnrichAsync(
            Identity(TriageConstants.ProviderConfigId, TriageConstants.IssueIdentifierFor(Guid.NewGuid())), Project, CancellationToken.None);

        result.Should().Be(EnrichmentResult.Unavailable.Instance);
    }

    [Fact]
    public async Task WithoutRepositoryListOrStore_CannotBeEnriched()
    {
        (await Enricher(store: null).EnrichAsync(Identity("t-api", "431"), Project, CancellationToken.None)).Should().Be(EnrichmentResult.Unavailable.Instance);

        _infra.ProjectContext = null;
        (await Enricher(_store.Object).EnrichAsync(Identity("t-api", "431"), Project, CancellationToken.None)).Should().Be(EnrichmentResult.Unavailable.Instance);
    }

    [Fact]
    public async Task ImplementationRuns_StillKeepTheOldestComments()
    {
        await Enricher(_store.Object).EnrichAsync(
            Identity("t-api", "431") with { TaskType = WorkItemTaskType.Implementation, RunType = PipelineRunType.Implementation },
            Project, CancellationToken.None);

        _infra.Captured!.NewestComments.Should().BeFalse();
    }

    // ── TriageContextRenderer ────────────────────────────────────────────────

    [Fact]
    public void Context_ForATracker_LeavesOutOperatorTriagesTitlesAndSummaries()
    {
        var other = OperatorTriage(new TriageAttempt
        {
            WorkItemId = "x",
            StartedAt = DateTimeOffset.UtcNow,
            Result = new TriageResult { Verdict = TriageVerdict.CauseFound, Summary = "SECRET internal detail" },
        }) with
        { Title = "Login slow" };

        var tracker = TriageContextRenderer.RenderContext(null, "run-1", [other], reportToTracker: true);
        var app = TriageContextRenderer.RenderContext(null, "run-1", [other], reportToTracker: false);

        tracker.Should().NotContain("Login slow", "an operator triage's title is private text").And.NotContain("SECRET internal detail")
            .And.Contain("(an operator triage)").And.Contain("Do not quote them");
        app.Should().Contain("Login slow");
        app.Should().Contain("SECRET internal detail");
    }

    [Fact]
    public void ToIssueDetail_RendersTheFormAsTheIssueBody()
    {
        var triage = OperatorTriage() with
        {
            Request = new TriageRequest
            {
                Title = "t",
                WhatHappened = "502 on pay",
                Expected = "200",
                Where = "POST /pay",
                Version = "2.14.0",
                Links = "trace 4bf9",
                AlreadyTried = "restart",
                From = DateTimeOffset.Parse("2026-10-10T13:45:00Z"),
            },
        };

        var issue = TriageContextRenderer.ToIssueDetail(triage);

        issue.Identifier.Should().Be(TriageConstants.IssueIdentifierFor(triage.Id));
        issue.Description.Should().Contain("502 on pay").And.Contain("POST /pay").And.Contain("2.14.0")
            .And.Contain("trace 4bf9").And.Contain("restart").And.Contain("2026-10-10 13:45 UTC").And.Contain("still happening")
            .And.Contain("Reported by ben");
    }

    [Fact]
    public void Context_ThirdAttempt_KeepsTheFeedbackThatStartedTheSecond()
    {
        var created = DateTimeOffset.UtcNow;
        var triage = OperatorTriage(
            new TriageAttempt
            {
                WorkItemId = "run-1",
                StartedAt = created,
                Result = new TriageResult
                {
                    Verdict = TriageVerdict.Inconclusive,
                    Summary = "No cause yet",
                    Questions = [new TriageQuestion { Question = "Which region?" }],
                },
            },
            new TriageAttempt
            {
                WorkItemId = "run-2",
                StartedAt = created,
                Feedback = new TriageFeedback
                {
                    Author = "ana",
                    CreatedAt = created,
                    Answers = [new TriageAnswer { Question = "Which region?", Answer = "eu-west only" }],
                },
                Result = new TriageResult { Verdict = TriageVerdict.CauseFound, Summary = "DNS in eu-west" },
            },
            new TriageAttempt
            {
                WorkItemId = "run-3",
                StartedAt = created,
                Feedback = new TriageFeedback { Text = "Check the CDN too", CreatedAt = created },
            });

        var rendered = TriageContextRenderer.RenderContext(triage, "run-3", [], reportToTracker: false);

        rendered.Should().Contain("eu-west only")
            .And.Contain("Feedback from ana that started this attempt:")
            .And.Contain("## Feedback for this attempt")
            .And.Contain("Check the CDN too");
        var answerIndex = rendered.IndexOf("eu-west only", StringComparison.Ordinal);
        var attempt2Index = rendered.IndexOf("### Attempt 2", StringComparison.Ordinal);
        var summaryIndex = rendered.IndexOf("DNS in eu-west", StringComparison.Ordinal);
        var currentFeedbackIndex = rendered.IndexOf("## Feedback for this attempt", StringComparison.Ordinal);
        var currentTextIndex = rendered.IndexOf("Check the CDN too", StringComparison.Ordinal);
        answerIndex.Should().BeGreaterThan(attempt2Index).And.BeLessThan(summaryIndex);
        currentTextIndex.Should().BeGreaterThan(currentFeedbackIndex);
    }

    [Fact]
    public void Context_SecondAttempt_ShowsItsFeedbackOnlyOnce()
    {
        var created = DateTimeOffset.UtcNow;
        var triage = OperatorTriage(
            new TriageAttempt
            {
                WorkItemId = "run-1",
                StartedAt = created,
                Result = new TriageResult { Verdict = TriageVerdict.Inconclusive, Summary = "No cause yet" },
            },
            new TriageAttempt
            {
                WorkItemId = "run-2",
                StartedAt = created,
                Feedback = new TriageFeedback { Text = "Look at the queue", CreatedAt = created },
            });

        var rendered = TriageContextRenderer.RenderContext(triage, "run-2", [], reportToTracker: false);

        var occurrences = rendered.Split("Look at the queue", StringSplitOptions.None).Length - 1;
        occurrences.Should().Be(1);
        rendered.IndexOf("Look at the queue", StringComparison.Ordinal)
            .Should().BeGreaterThan(rendered.IndexOf("## Feedback for this attempt", StringComparison.Ordinal));
    }
}
