using System.Diagnostics;
using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Services.Notifications;

namespace CodingAgent.Pipeline.UnitTests.Notifications;

public class NotificationEventFactoryTests
{
    private const string ProjectId = "0b5c6c8e-2f37-4a39-9b4e-3f1f0c6e8a11";
    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 16, 13, 52, 30, TimeSpan.Zero);

    private static PipelineRun CreateRun(
        PipelineRunType runType = PipelineRunType.Implementation,
        string issueProviderConfigId = "ip",
        string? projectId = ProjectId,
        string? projectName = "frontend") => new()
        {
            RunId = "3f2b8c1e-5d4a-4e7b-9c1d-2a6f8e0b4c71",
            IssueIdentifier = "acme/frontend#812",
            IssueTitle = "Add dark mode toggle",
            IssueProviderConfigId = issueProviderConfigId,
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            ProjectId = projectId,
            ProjectName = projectName,
            RunType = runType,
        };

    private static TriageEditableDraft Draft(string id)
    {
        var draft = new TriageDraft
        {
            Id = id,
            TargetRepository = "frontend",
            Title = "Fix login",
            Body = "Body"
        };
        return new TriageEditableDraft { Current = draft, Original = draft };
    }

    private static TriageRecord CreateTriage(TriageState state) => new()
    {
        Id = Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7"),
        ProjectId = ProjectId,
        Source = TriageSource.Issue,
        Title = "Login fails after the 12-15 deploy",
        IssueUrl = "https://github.com/acme/frontend/issues/820",
        Drafts = [Draft("d1"), Draft("d2")],
        State = state,
        CreatedAt = OccurredAt.AddHours(-1),
        UpdatedAt = OccurredAt,
    };

    [Theory]
    [InlineData(RunOutcome.Failed, PipelineRunType.Implementation, NotificationEventKinds.RunFailed, "Failed")]
    [InlineData(RunOutcome.Timeout, PipelineRunType.Implementation, NotificationEventKinds.RunFailed, "Timed out")]
    [InlineData(RunOutcome.DraftPr, PipelineRunType.Implementation, NotificationEventKinds.RunFailed, "Draft PR")]
    [InlineData(RunOutcome.NeedsRefinement, PipelineRunType.Implementation, NotificationEventKinds.RunNeedsRefinement, "Needs refinement")]
    [InlineData(RunOutcome.PrCreated, PipelineRunType.Implementation, NotificationEventKinds.RunPrReady, "PR ready for review")]
    [InlineData(RunOutcome.Succeeded, PipelineRunType.DecompositionAnalysis, NotificationEventKinds.PlanReady, "Succeeded")]
    public void ForRun_MapsOutcomeToKind(
        RunOutcome outcome,
        PipelineRunType runType,
        string expectedKind,
        string expectedOutcome)
    {
        var result = NotificationEventFactory.ForRun(CreateRun(runType), outcome, OccurredAt);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(expectedKind);
        result.Values["run.outcome"].Should().Be(expectedOutcome);
    }

    [Theory]
    [InlineData(RunOutcome.Succeeded, PipelineRunType.Implementation)]
    [InlineData(RunOutcome.Succeeded, PipelineRunType.Review)]
    [InlineData(RunOutcome.WontDo, PipelineRunType.Implementation)]
    [InlineData(RunOutcome.Cancelled, PipelineRunType.Implementation)]
    [InlineData(RunOutcome.ConflictRestart, PipelineRunType.Implementation)]
    [InlineData(RunOutcome.Requeued, PipelineRunType.Implementation)]
    [InlineData(null, PipelineRunType.Implementation)]
    public void ForRun_ReturnsNull(RunOutcome? outcome, PipelineRunType runType)
    {
        NotificationEventFactory.ForRun(CreateRun(runType), outcome, OccurredAt).Should().BeNull();
    }

    [Fact]
    public void ForRun_ConsolidationRun_ReturnsNull()
    {
        var run = CreateRun(issueProviderConfigId: ConsolidationConstants.ProviderConfigId);

        NotificationEventFactory.ForRun(run, RunOutcome.Failed, OccurredAt).Should().BeNull();
    }

    [Fact]
    public void ForRun_ReworkRun_IsNamedRework()
    {
        var result = NotificationEventFactory.ForRun(CreateRun(runType: PipelineRunType.Rework), RunOutcome.Failed, OccurredAt);

        result!.Values["run.type"].Should().Be("Rework");
    }

    [Fact]
    public void ForRun_EpicReviewThatWaitsForAPerson_IsPlanReady()
    {
        var run = CreateRun(runType: PipelineRunType.EpicReview);
        run.FinalLabel = AgentLabels.Review;

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Succeeded, OccurredAt);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(NotificationEventKinds.PlanReady);
        result.Values["run.type"].Should().Be("Epic review");
    }

    [Fact]
    public void ForRun_EpicReviewThatEndsDone_SendsNothing()
    {
        var run = CreateRun(runType: PipelineRunType.EpicReview);
        run.FinalLabel = AgentLabels.Done;

        NotificationEventFactory.ForRun(run, RunOutcome.Succeeded, OccurredAt).Should().BeNull();
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Review)]
    [InlineData(PipelineRunType.Decomposition)]
    public void ForRun_AnotherSucceededRunWithTheReviewLabel_SendsNothing(PipelineRunType runType)
    {
        var run = CreateRun(runType: runType);
        run.FinalLabel = AgentLabels.Review;

        NotificationEventFactory.ForRun(run, RunOutcome.Succeeded, OccurredAt).Should().BeNull();
    }

    [Fact]
    public void ForRun_FillsEveryPlaceholderOfTheKind()
    {
        var run = CreateRun(runType: PipelineRunType.DecompositionAnalysis);

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Timeout, OccurredAt);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(NotificationEventKinds.RunFailed);
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
        result.Values["time"].Should().Be("2026-12-16 13:52 UTC");
        result.Values["run.type"].Should().Be("Decomposition analysis");
        result.Values["run.outcome"].Should().Be("Timed out");
        result.Values["run.url"].Should().Be("");
        result.CockpitPath.Should().Be($"/runs/{run.RunId}");
        result.ProjectId.Should().Be(Guid.Parse(ProjectId));
        result.RunId.Should().Be(run.RunId);
    }

    [Fact]
    public void ForRun_NullFields_BecomeEmptyStrings()
    {
        var run = CreateRun(projectName: null);

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Failed, OccurredAt);

        result.Should().NotBeNull();
        result!.Values["project"].Should().Be("");
        result.Values["issue.url"].Should().Be("");
        result.Values["pr.url"].Should().Be("");
        result.Values["failure"].Should().Be("");
        result.Values["agent"].Should().Be("");
        result.Values["model"].Should().Be("");
    }

    [Fact]
    public void ForRun_FailureIsRedactedAndCut()
    {
        var run = CreateRun();
        run.FailureReason = "push failed: token=ghp_abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 400);

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Failed, OccurredAt);

        var failure = result!.Values["failure"];
        failure.Should().NotContain("ghp_");
        failure.Should().Contain("token=***");
        failure.Length.Should().Be(300);
        failure.Should().EndWith("…");
    }

    [Fact]
    public void ForRun_InvalidProjectId_GivesNullProjectId()
    {
        var run = CreateRun(projectId: "not-a-guid");

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Failed, OccurredAt);

        result.Should().NotBeNull();
        result!.ProjectId.Should().BeNull();
    }

    [Fact]
    public void ForRun_CapturesCurrentActivity()
    {
        using var activity = new Activity("test").Start();

        var result = NotificationEventFactory.ForRun(CreateRun(), RunOutcome.Failed, OccurredAt);

        result!.ParentContext.TraceId.Should().Be(activity.TraceId);
    }

    [Fact]
    public void ForRejectedRun_IsRunFailedWithTheReason()
    {
        var run = CreateRun();

        var result = NotificationEventFactory.ForRejectedRun(run, "rejected by gate", OccurredAt);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(NotificationEventKinds.RunFailed);
        result.Values["run.outcome"].Should().Be("Failed");
        result.Values["failure"].Should().Be("rejected by gate");
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
    }

    [Fact]
    public void ForRejectedRun_ConsolidationRun_ReturnsNull()
    {
        var run = CreateRun(issueProviderConfigId: ConsolidationConstants.ProviderConfigId);

        NotificationEventFactory.ForRejectedRun(run, "rejected", OccurredAt).Should().BeNull();
    }

    [Theory]
    [InlineData(TriageState.NeedsReview, "RCA to review")]
    [InlineData(TriageState.NeedsInput, "Questions to answer")]
    public void ForTriage_NeedsReviewAndNeedsInput(TriageState state, string expectedState)
    {
        var triage = CreateTriage(state);

        var result = NotificationEventFactory.ForTriage(triage, "frontend", OccurredAt);

        result.Should().NotBeNull();
        result!.Kind.Should().Be(NotificationEventKinds.TriageNeedsYou);
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
        result.Values["triage.state"].Should().Be(expectedState);
        result.Values["drafts"].Should().Be("2");
        result.Values["project"].Should().Be("frontend");
        result.Values["triage.title"].Should().Be(triage.Title);
        result.Values["issue.url"].Should().Be(triage.IssueUrl);
        result.Values["triage.url"].Should().Be("");
        result.CockpitPath.Should().Be($"/triage/{triage.Id:D}");
        result.TriageId.Should().Be(triage.Id);
        result.ProjectId.Should().Be(Guid.Parse(ProjectId));
    }

    [Theory]
    [InlineData(TriageState.New)]
    [InlineData(TriageState.NotABug)]
    [InlineData(TriageState.Duplicate)]
    [InlineData(TriageState.IssuesCreated)]
    [InlineData(TriageState.Dismissed)]
    public void ForTriage_OtherStates_ReturnNull(TriageState state)
    {
        NotificationEventFactory.ForTriage(CreateTriage(state), "frontend", OccurredAt).Should().BeNull();
    }

    [Fact]
    public void ForCredentialPaused_FillsValues()
    {
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription,
            CredentialPauseReasons.QuotaExhausted,
            CredentialPauseSources.Auto,
            OccurredAt.AddMinutes(-5),
            new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero),
            "You have reached your usage limit.");

        var result = NotificationEventFactory.ForCredentialPaused(pause, OccurredAt);

        result.Kind.Should().Be(NotificationEventKinds.CredentialPaused);
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
        result.Values["event"].Should().Be("Credential paused");
        result.Values["time"].Should().Be("2026-12-16 13:52 UTC");
        result.Values["project"].Should().Be("");
        result.Values["credential"].Should().Be("claude-subscription");
        result.Values["reason"].Should().Be("quota used up");
        result.Values["source"].Should().Be("auto");
        result.Values["until"].Should().Be("2026-12-16 18:00 UTC");
        result.Values["detail"].Should().Be("You have reached your usage limit.");
        result.ProjectId.Should().BeNull();
        result.CockpitPath.Should().Be("/settings?section=agent-credentials");
        result.Credential.Should().Be("claude-subscription");
        result.OccurredAt.Should().Be(OccurredAt);
    }

    [Fact]
    public void ForCredentialPaused_NoUntil_IsUnknown()
    {
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription,
            CredentialPauseReasons.QuotaExhausted,
            CredentialPauseSources.Auto,
            OccurredAt,
            null,
            "Detail");

        var result = NotificationEventFactory.ForCredentialPaused(pause, OccurredAt);

        result.Values["until"].Should().Be("unknown");
    }

    [Fact]
    public void ForCredentialResumed_FillsValues()
    {
        var result = NotificationEventFactory.ForCredentialResumed("claude-subscription", "manual", OccurredAt);

        result.Kind.Should().Be(NotificationEventKinds.CredentialResumed);
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
        result.Values["event"].Should().Be("Credential available again");
        result.Values["time"].Should().Be("2026-12-16 13:52 UTC");
        result.Values["project"].Should().Be("");
        result.Values["credential"].Should().Be("claude-subscription");
        result.Values["reason"].Should().Be("");
        result.Values["source"].Should().Be("manual");
        result.Values["until"].Should().Be("");
        result.Values["detail"].Should().Be("");
        result.ProjectId.Should().BeNull();
        result.CockpitPath.Should().Be("/settings?section=agent-credentials");
        result.Credential.Should().Be("claude-subscription");
    }

    [Fact]
    public void ForRun_FillsAllRunPlaceholders()
    {
        var run = CreateRun();
        run.IssueUrl = "https://github.com/acme/frontend/issues/812";
        run.PullRequestUrl = "https://github.com/acme/frontend/pull/813";
        run.FailureReason = "gate failed";
        run.AgentProfileName = "Kiro";
        run.ModelName = "auto";

        var result = NotificationEventFactory.ForRun(run, RunOutcome.Failed, OccurredAt);

        result.Should().NotBeNull();
        result.Values.Keys.Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(result.Kind).ToArray());
        result.Values["event"].Should().Be("Run failed");
        result.Values["project"].Should().Be("frontend");
        result.Values["time"].Should().Be("2026-12-16 13:52 UTC");
        result.Values["issue.title"].Should().Be("Add dark mode toggle");
        result.Values["issue.id"].Should().Be("acme/frontend#812");
        result.Values["issue.url"].Should().Be("https://github.com/acme/frontend/issues/812");
        result.Values["run.type"].Should().Be("Implementation");
        result.Values["run.outcome"].Should().Be("Failed");
        result.Values["run.url"].Should().Be("");
        result.Values["pr.url"].Should().Be("https://github.com/acme/frontend/pull/813");
        result.Values["failure"].Should().Be("gate failed");
        result.Values["agent"].Should().Be("Kiro");
        result.Values["model"].Should().Be("auto");
    }

    [Fact]
    public void ForRejectedRun_ReasonIsRedactedAndCut()
    {
        var run = CreateRun();
        var reason = "push failed: token=ghp_abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 400);

        var result = NotificationEventFactory.ForRejectedRun(run, reason, OccurredAt);

        var failure = result!.Values["failure"];
        failure.Should().NotContain("ghp_");
        failure.Should().Contain("token=***");
        failure.Length.Should().Be(300);
        failure.Should().EndWith("…");
    }

    [Fact]
    public void ForCredentialPaused_DetailIsRedactedAndCut()
    {
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription,
            CredentialPauseReasons.QuotaExhausted,
            CredentialPauseSources.Auto,
            OccurredAt,
            null,
            "push failed: token=ghp_abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 400));

        var result = NotificationEventFactory.ForCredentialPaused(pause, OccurredAt);

        var detail = result.Values["detail"];
        detail.Should().NotContain("ghp_");
        detail.Should().Contain("token=***");
        detail.Length.Should().Be(300);
        detail.Should().EndWith("…");
    }

    [Fact]
    public void AllFactoryMethods_CaptureActivityAndOccurredAt()
    {
        using var activity = new Activity("test").Start();
        var pause = new AgentCredentialPause(
            AgentCredentials.ClaudeSubscription,
            CredentialPauseReasons.QuotaExhausted,
            CredentialPauseSources.Auto,
            OccurredAt,
            null,
            "Detail");

        var events = new[]
        {
            NotificationEventFactory.ForRun(CreateRun(), RunOutcome.Failed, OccurredAt)!,
            NotificationEventFactory.ForRejectedRun(CreateRun(), "rejected", OccurredAt)!,
            NotificationEventFactory.ForTriage(CreateTriage(TriageState.NeedsReview), "frontend", OccurredAt)!,
            NotificationEventFactory.ForCredentialPaused(pause, OccurredAt),
            NotificationEventFactory.ForCredentialResumed("claude-subscription", "manual", OccurredAt),
        };

        foreach (var notification in events)
        {
            notification.ParentContext.TraceId.Should().Be(activity.TraceId);
            notification.OccurredAt.Should().Be(OccurredAt);
        }
    }
}
