using AwesomeAssertions;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Models;
using StackExchange.Redis;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="PipelineRunFactory.FromDistributionRequest"/>.
/// </summary>
public sealed class PipelineRunFactoryTests
{
    [Fact]
    public void FromDistributionRequest_Creates_PipelineRun_WithAllFields()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#42",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "manual",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            RunId = "run-abc-123",
            RunType = PipelineRunType.Review,
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#42",
                Title = "My Issue Title",
                Description = "desc",
                Labels = ["bug"]
            }
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request, "agent-7");

        // Assert
        run.RunId.Should().Be("run-abc-123");
        run.IssueIdentifier.Value.Should().Be("owner/repo#42");
        run.IssueTitle.Should().Be("My Issue Title");
        run.IssueProviderConfigId.Should().Be("ip-1");
        run.RepoProviderConfigId.Should().Be("rp-1");
        run.RunType.Should().Be(PipelineRunType.Review);
        run.InitiatedBy.Should().Be("manual");
        run.AgentId.Should().Be("agent-7");
    }

    [Fact]
    public void FromDistributionRequest_FallsBackToIssueIdentifier_WhenIssueDetailIsNull()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#99",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-no-detail",
            IssueDetail = null
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.IssueTitle.Should().Be("owner/repo#99");
    }

    [Fact]
    public void FromDistributionRequest_DefaultsInitiatedBy_WhenNull()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#5",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = null!,
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-no-initiator"
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.InitiatedBy.Should().Be("rehydrated");
    }

    [Fact]
    public void FromDistributionRequest_SetsInitialStep_WhenProvided()
    {
        // Arrange
        var request = CreateMinimalRequest("run-step-test");

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request, initialStep: PipelineStep.GeneratingCode);

        // Assert
        run.CurrentStep.Should().Be(PipelineStep.GeneratingCode);
    }

    [Fact]
    public void FromDistributionRequest_DefaultsToCreatedStep_WhenInitialStepIsNull()
    {
        // Arrange
        var request = CreateMinimalRequest("run-default-step");

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request, initialStep: null);

        // Assert
        run.CurrentStep.Should().Be(PipelineStep.Created);
    }

    [Fact]
    public void FromDistributionRequest_SetsAgentIdNull_WhenNotProvided()
    {
        // Arrange
        var request = CreateMinimalRequest("run-no-agent");

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.AgentId.Should().BeNull();
    }

    [Fact]
    public void FromDistributionRequest_WithExplicitStartedAt_UsesProvidedTimestamp()
    {
        // Arrange
        var request = CreateMinimalRequest("run-explicit-start");
        var timestamp = new DateTimeOffset(2024, 6, 15, 8, 30, 0, TimeSpan.Zero);

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request, startedAt: timestamp);

        // Assert
        run.StartedAtOffset.Should().Be(timestamp);
#pragma warning disable CS0618
        run.StartedAt.Should().Be(timestamp.UtcDateTime);
#pragma warning restore CS0618
    }

    [Fact]
    public void FromDistributionRequest_WithoutStartedAt_DefaultsToApproximatelyUtcNow()
    {
        // Arrange
        var request = CreateMinimalRequest("run-default-start");
        var before = DateTimeOffset.UtcNow;

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        var after = DateTimeOffset.UtcNow;
        run.StartedAtOffset.Should().BeOnOrAfter(before);
        run.StartedAtOffset.Should().BeOnOrBefore(after);
    }

    [Fact]
    public void FromDistributionRequest_FallsBackToIssueIdentifier_WhenTitleIsEmpty()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#77",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-empty-title",
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#77",
                Title = "",
                Description = "some description",
                Labels = ["bug"]
            }
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.IssueTitle.Should().Be("owner/repo#77");
    }

    [Fact]
    public void FromDistributionRequest_FallsBackToIssueIdentifier_WhenTitleIsNull()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#88",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-null-title",
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#88",
                Title = null!,
                Description = "some description",
                Labels = []
            }
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.IssueTitle.Should().Be("owner/repo#88");
    }

    [Fact]
    public void FromDistributionRequest_UsesTitle_WhenTitleIsPopulated()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#55",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "manual",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-real-title",
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#55",
                Title = "Real Title",
                Description = "desc",
                Labels = ["feature"]
            }
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.IssueTitle.Should().Be("Real Title");
    }

    [Fact]
    public void FromDistributionRequest_PropagatesProjectIdAndProjectName()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#200",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-project-propagation",
            RunType = PipelineRunType.Implementation,
            ProjectId = new Guid("019f1860-8b18-7b7e-ba7c-89afe24853b1"),
            ProjectName = "Default"
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request, "agent-1");

        // Assert
        run.ProjectId.Should().Be("019f1860-8b18-7b7e-ba7c-89afe24853b1");
        run.ProjectName.Should().Be("Default");
    }

    [Fact]
    public void FromDistributionRequest_ProjectFieldsRemainNull_WhenRequestHasNoProject()
    {
        // Arrange
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "owner/repo#201",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "",
            TimeoutSeconds = 1800,
            RunId = "run-no-project",
            RunType = PipelineRunType.Implementation,
            ProjectId = null,
            ProjectName = null
        };

        // Act
        var run = PipelineRunFactory.FromDistributionRequest(request);

        // Assert
        run.ProjectId.Should().BeNull();
        run.ProjectName.Should().BeNull();
    }

    // ── Spec 053: the pinned route ──────────────────────────────────────────

    private static readonly AgentRouteSnapshot Route =
        new("profile-kiro", "Kiro", JobTemplateProviderType.Kiro, "claude-opus-4", "high", AgentRouteSource.Repository);

    [Fact]
    public void CreateFromWorkItem_CopiesTheRoutesProfileModelAndEffort()
    {
        var run = PipelineRunFactory.CreateFromWorkItem(Guid.NewGuid(), CreateMinimalRequest("ignored") with { Route = Route })!;

        run.Should().BeEquivalentTo(new { AgentProfileId = "profile-kiro", AgentProfileName = "Kiro", ModelName = "claude-opus-4", AgentEffort = "high" });
    }

    [Fact]
    public void CreateFromWorkItem_AConsolidation_CopiesTheRoute()
    {
        var run = PipelineRunFactory.CreateFromWorkItem(Guid.NewGuid(), CreateConsolidationRequest() with { Route = Route })!;

        run.Should().BeEquivalentTo(new { AgentProfileId = "profile-kiro", AgentProfileName = "Kiro", ModelName = "claude-opus-4", AgentEffort = "high" });
    }

    [Fact]
    public void FromDistributionRequest_WithoutARoute_LeavesTheProfileFieldsEmpty()
    {
        var run = PipelineRunFactory.FromDistributionRequest(CreateMinimalRequest("run-no-route"));

        run.Should().BeEquivalentTo(new { AgentProfileId = (string?)null, AgentProfileName = (string?)null, AgentEffort = (string?)null });
    }

    [Fact]
    public void CreateFromRequest_CarriesReviewPrAuthorVerified()
    {
        // The default is false, so only a true value shows that the factory copies the flag.
        var request = CreateMinimalRequest("run-review") with
        {
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = true
        };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.ReviewPrAuthorVerified.Should().BeTrue();
        run.ReviewPrAuthor.Should().Be("alice");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FromDistributionRequest_KeepsIsEpicCheck(bool isEpicCheck)
    {
        var request = CreateMinimalRequest("run-epic-check") with
        {
            TaskType = WorkItemTaskType.Triage,
            RunType = PipelineRunType.Triage,
            IsEpicCheck = isEpicCheck
        };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.IsEpicCheck.Should().Be(isEpicCheck);
    }

    private static JobDistributionRequest CreateMinimalRequest(string runId) => new()
    {
        IssueIdentifier = "owner/repo#1",
        IssueProviderConfigId = "ip-1",
        RepoProviderConfigId = "rp-1",
        InitiatedBy = "test",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = "",
        TimeoutSeconds = 1800,
        RunId = runId
    };

    // ── CreateFromWorkItem — consolidation branch ─────────────────────────────

    private static JobDistributionRequest CreateConsolidationRequest() => new()
    {
        IssueIdentifier = "consolidation#1",
        IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
        RepoProviderConfigId = "rp-1",
        InitiatedBy = InitiatedByConstants.ConsolidationManual,
        TaskType = WorkItemTaskType.Consolidation,
        AgentSelector = "consolidation",
        TimeoutSeconds = 3600,
        RunType = PipelineRunType.Consolidation
    };

    [Fact]
    public void CreateFromWorkItem_ConsolidationTaskType_ReturnsNonNullRunWithConsolidationRunType()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();

        // Act
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request);

        // Assert
        run.Should().NotBeNull();
        run!.RunType.Should().Be(PipelineRunType.Consolidation);
    }

    [Fact]
    public void CreateFromWorkItem_ConsolidationRunType_ReturnsNonNullRunWithConsolidationRunType()
    {
        // Arrange — trigger via RunType path (not TaskType)
        var workItemId = Guid.NewGuid();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "consolidation#2",
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-1",
            InitiatedBy = InitiatedByConstants.ConsolidationManual,
            TaskType = WorkItemTaskType.Implementation,   // TaskType is NOT consolidation here
            AgentSelector = "consolidation",
            TimeoutSeconds = 3600,
            RunType = PipelineRunType.Consolidation        // RunType triggers the guard
        };

        // Act
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request);

        // Assert
        run.Should().NotBeNull();
        run!.RunType.Should().Be(PipelineRunType.Consolidation);
    }

    [Fact]
    public void CreateFromWorkItem_ConsolidationRun_HasCorrectInitiatedByAndSentinelProviderConfigId()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();

        // Act
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;

        // Assert
        run.InitiatedBy.Should().Be(InitiatedByConstants.ConsolidationManual);
        // IssueProviderConfigId MUST be the sentinel — AgentJobLifecycleService routes to
        // ConsolidationJobCompletionStrategy based on this value, NOT on RunType.
        run.IssueProviderConfigId.Should().Be(ConsolidationConstants.ProviderConfigId);
    }

    [Fact]
    public void CreateFromWorkItem_ConsolidationRun_UsesWorkItemIdAsRunId()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();

        // Act
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;

        // Assert
        run.RunId.Should().Be(workItemId.ToString());
    }

    [Fact]
    public void CreateFromWorkItem_ConsolidationRun_CopiesTemplateName()
    {
        // Arrange
        var request = CreateConsolidationRequest() with { ConsolidationTemplateId = "tpl-1", ConsolidationTemplateName = "my-template" };

        // Act
        var run = PipelineRunFactory.CreateFromWorkItem(Guid.NewGuid(), request)!;

        // Assert
        run.ConsolidationTemplateName.Should().Be("my-template");
        // TODO: [WARNING] Add a complementary test case: a request with ConsolidationTemplateId = null
        // and ConsolidationTemplateName = "my-template" should produce run.ConsolidationTemplateName == null.
        // The factory copies the name as-is from the request; the null-guard lives in ConsolidationService
        // (scope.TemplateIdValue is null ? null : scope.TemplateName). A factory bug that ignores that guard
        // would not be caught by this test alone. See review-findings-testqualityreviewer.md.
    }

    [Fact]
    public void ConsolidationRun_ResultFields_RoundTripThroughSummaryAndRedisHash()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;

        // Set the result fields
        run.ConsolidationType = ConsolidationRunType.RefactoringDetection;
        run.ConsolidationTemplateId = "template-abc";
        run.ConsolidationResultSummary = "Created 3 refactoring issues.";
        run.ConsolidationTemplateName = "my-template";

        // Act — SummaryJson round-trip
        var summary = run.ToSummary();

        // Assert — SummaryJson
        summary.ConsolidationType.Should().Be(ConsolidationRunType.RefactoringDetection);
        summary.ConsolidationTemplateId.Should().Be("template-abc");
        summary.ConsolidationResultSummary.Should().Be("Created 3 refactoring issues.");
        summary.ConsolidationTemplateName.Should().Be("my-template");

        // Act — Redis hash round-trip
        var restored = PipelineRunHashExtensions.FromHash(run.ToHashEntries())!;

        // Assert — Redis hash
        restored.ConsolidationType.Should().Be(ConsolidationRunType.RefactoringDetection,
            "ConsolidationType must survive the Redis hash round-trip");
        restored.ConsolidationTemplateId.Should().Be("template-abc",
            "ConsolidationTemplateId must survive the Redis hash round-trip");
        restored.ConsolidationResultSummary.Should().Be("Created 3 refactoring issues.",
            "ConsolidationResultSummary must survive the Redis hash round-trip");
        restored.ConsolidationTemplateName.Should().Be("my-template",
            "ConsolidationTemplateName must survive the Redis hash round-trip");
    }

    [Fact]
    public void ConsolidationRun_RefactoringScanOutcome_RoundTripThroughSummaryAndRedisHash()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;

        var scanOutcome = new RefactoringScanOutcome
        {
            Detectors =
            [
                new RefactoringDetectorOutcome { Name = "Structural debt", Succeeded = true, FindingCount = 5 }
            ],
            ProposalCount = 2,
            CreatedIssues =
            [
                new CreatedIssueInfo { Identifier = "42", Title = "Fix duplication", Url = "https://github.com/test/repo/issues/42", Category = "duplication" }
            ],
            DroppedProposals =
            [
                new RefactoringProposalNote { Title = "Out-of-scope proposal", Category = "bug", Reason = "category is outside the scan focus" }
            ],
            UnfiledProposals = [],
            AnalyzedCommitSha = "abc123",
            MaxIssues = 3,
            HotspotLookbackDays = 90,
            ReviewEnabled = true,
            AutoDispatch = false
        };
        run.RefactoringScanOutcome = scanOutcome;

        // Act — SummaryJson round-trip
        var summary = run.ToSummary();

        // Assert — SummaryJson
        summary.RefactoringScanOutcome.Should().NotBeNull();
        summary.RefactoringScanOutcome.Should().BeEquivalentTo(scanOutcome);

        // Act — Redis hash round-trip
        var restored = PipelineRunHashExtensions.FromHash(run.ToHashEntries())!;

        // Assert — Redis hash
        restored.RefactoringScanOutcome.Should().NotBeNull(
            "RefactoringScanOutcome must survive the Redis hash round-trip");
        restored.RefactoringScanOutcome.Should().BeEquivalentTo(scanOutcome,
            "all fields of RefactoringScanOutcome must survive the Redis hash round-trip");
    }

    [Fact]
    public void ConsolidationRun_NullResultFields_RoundTripAsNullThroughSummaryAndRedisHash()
    {
        // Arrange — verify null fields survive as null (not empty string or default)
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;
        // Leave ConsolidationType, ConsolidationTemplateId, ConsolidationResultSummary, ConsolidationTemplateName at null
        // TODO: [WARNING] ConsolidationTemplateName is not asserted below. Add assertions for
        // summary.ConsolidationTemplateName.Should().BeNull() and restored.ConsolidationTemplateName.Should().BeNull()
        // to verify that the ToHashEntries ?? "" → OptionalString → null round-trip is correct for this field.
        // See review-findings-testqualityreviewer.md.

        // Act
        var summary = run.ToSummary();
        var restored = PipelineRunHashExtensions.FromHash(run.ToHashEntries())!;

        // Assert — SummaryJson
        summary.ConsolidationType.Should().BeNull();
        summary.ConsolidationTemplateId.Should().BeNull();
        summary.ConsolidationResultSummary.Should().BeNull();

        // Assert — Redis hash
        restored.ConsolidationType.Should().BeNull();
        restored.ConsolidationTemplateId.Should().BeNull();
        restored.ConsolidationResultSummary.Should().BeNull();
    }

    [Fact]
    public void ConsolidationRun_BrainConsolidationOutcome_RoundTripThroughSummaryAndRedisHash()
    {
        // Arrange
        var workItemId = Guid.NewGuid();
        var request = CreateConsolidationRequest();
        var run = PipelineRunFactory.CreateFromWorkItem(workItemId, request)!;

        var brainOutcome = new BrainConsolidationOutcome
        {
            FilesModified = 5,
            EntriesMerged = 3,
            ContradictionsResolved = 1,
            EntriesPruned = 2,
            PushedCommitSha = "abc123",
            PushedCommitUrl = "https://example.com/commit/abc123",
            PushAttempts = 2,
            BaseBranch = "main"
        };
        run.BrainConsolidationOutcome = brainOutcome;

        // Act — SummaryJson round-trip
        var summary = run.ToSummary();

        // Assert — SummaryJson
        summary.BrainConsolidationOutcome.Should().NotBeNull();
        summary.BrainConsolidationOutcome.Should().BeEquivalentTo(brainOutcome);

        // Act — Redis hash round-trip
        var restored = PipelineRunHashExtensions.FromHash(run.ToHashEntries())!;

        // Assert — Redis hash
        restored.BrainConsolidationOutcome.Should().NotBeNull(
            "BrainConsolidationOutcome must survive the Redis hash round-trip");
        restored.BrainConsolidationOutcome.Should().BeEquivalentTo(brainOutcome,
            "all fields of BrainConsolidationOutcome must survive the Redis hash round-trip");
    }

    // ── FromDistributionRequest — RunType routing ─────────────────────────
    // TODO: [WARNING] This routing block is missing a Review RunType test case.
    // FromDistributionRequest now passes Review-specific fields (ReviewPrBranchName, ReviewPrTargetBranch,
    // ReviewPrUrl, ReviewPrDescription, ReviewPrAuthor) through to CreateForRunType. A
    // FromDistributionRequest_Review_ProducesReviewRun test should be added to complement the four
    // cases present (Implementation, DecompositionAnalysis, Decomposition, Consolidation) and to
    // verify that Review-specific fields are correctly propagated through the factory.

    [Fact]
    public void FromDistributionRequest_Implementation_ProducesImplementationRun()
    {
        // TODO: [WARNING] This test asserts only run.RunType == Implementation. A regression where
        // Consolidation falls through to the same branch as Implementation would not be caught here
        // because RunType is a pass-through in CreateCore. The sentinel injection test below provides
        // the meaningful Consolidation regression guard. See TestQualityReviewer finding (issue #3344).
        var request = CreateMinimalRequest("run-impl") with { RunType = PipelineRunType.Implementation };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.RunType.Should().Be(PipelineRunType.Implementation);
    }

    [Fact]
    public void FromDistributionRequest_DecompositionAnalysis_ProducesDecompositionAnalysisRun()
    {
        var request = CreateMinimalRequest("run-decomp-analysis") with { RunType = PipelineRunType.DecompositionAnalysis };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.RunType.Should().Be(PipelineRunType.DecompositionAnalysis);
    }

    [Fact]
    public void FromDistributionRequest_Decomposition_ProducesDecompositionRun()
    {
        var request = CreateMinimalRequest("run-decomp") with { RunType = PipelineRunType.Decomposition };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.RunType.Should().Be(PipelineRunType.Decomposition);
    }

    [Fact]
    public void FromDistributionRequest_Consolidation_RunTypeIsConsolidation()
    {
        // TODO: [WARNING] This test asserts only run.RunType == PipelineRunType.Consolidation, which is
        // already covered by FromDistributionRequest_Consolidation_HasSentinelProviderConfigId below
        // (that test asserts both RunType and IssueProviderConfigId). These two tests exercise identical
        // setup and the first adds no unique coverage. Consider merging them or replacing this test with
        // a distinct assertion. See TestQualityReviewer finding (issue #3344).
        // Arrange — simulate a rehydrated consolidation work item (e.g. after API pod restart)
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "consolidation#1",
            IssueProviderConfigId = "real-provider-id",  // real ID — must be overridden by sentinel
            RepoProviderConfigId = "rp-1",
            InitiatedBy = InitiatedByConstants.ConsolidationManual,
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "consolidation",
            TimeoutSeconds = 3600,
            RunId = "run-consolidation",
            RunType = PipelineRunType.Consolidation
        };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        run.RunType.Should().Be(PipelineRunType.Consolidation);
    }

    [Fact]
    public void FromDistributionRequest_Consolidation_HasSentinelProviderConfigId()
    {
        // Regression test for the bug documented in the TODO comment at FromDistributionRequest:
        // a consolidation work item rehydrated after an API restart fell through the _ arm and
        // used the real IssueProviderConfigId instead of the sentinel, silently routing completion
        // through RegularJobCompletionStrategy instead of ConsolidationJobCompletionStrategy.
        var request = new JobDistributionRequest
        {
            IssueIdentifier = "consolidation#2",
            IssueProviderConfigId = "real-provider-id",  // real ID passed in the request
            RepoProviderConfigId = "rp-1",
            InitiatedBy = InitiatedByConstants.ConsolidationManual,
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "consolidation",
            TimeoutSeconds = 3600,
            RunId = "run-consolidation-sentinel",
            RunType = PipelineRunType.Consolidation
        };

        var run = PipelineRunFactory.FromDistributionRequest(request);

        // IssueProviderConfigId MUST be the sentinel — AgentJobLifecycleService routes to
        // ConsolidationJobCompletionStrategy based on this value, NOT on RunType.
        run.IssueProviderConfigId.Should().Be(ConsolidationConstants.ProviderConfigId);
        run.IssueProviderConfigId.Should().NotBe("real-provider-id");
    }
}
