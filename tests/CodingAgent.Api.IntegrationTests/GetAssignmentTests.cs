using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// Unit tests for <see cref="WorkItemAgentEndpoints.GetAssignment"/>.
/// Tests both the old-payload (full snapshot with ProviderConfigs != null)
/// and the new minimal-payload + fresh-fetch path (ProviderConfigs == null).
/// Also covers: <see cref="WorkItemEntityBuilder.BuildMinimalPayload"/> stripping mutable config.
/// </summary>
public sealed class GetAssignmentTests
{
    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static IDbContextFactory<PipelineDbContext> CreateDbFactory(string dbName)
    {
        var mock = new Mock<IDbContextFactory<PipelineDbContext>>();
        mock.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var opts = new DbContextOptionsBuilder<PipelineDbContext>()
                    .UseInMemoryDatabase(dbName)
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options;
                return new TestableDbContext(opts);
            });
        return mock.Object;
    }

    private static IProjectStore CreateNullProjectStore()
    {
        var mock = new Mock<IProjectStore>();
        mock.Setup(ps => ps.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineProject?)null);
        return mock.Object;
    }

    private static async Task<Guid> SeedWorkItemAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        WorkItemStatus status,
        string? payloadJson = null)
    {
        var id = Guid.NewGuid();
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = $"test/repo#{Guid.NewGuid():N}",
            IssueProviderConfigId = "prov-1",
            Status = status,
            Payload = payloadJson,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static JobDistributionRequest MakeFullRequest(string? steeringContent = null) => new()
    {
        IssueIdentifier = new IssueIdentifier("owner/repo#42"),
        IssueProviderConfigId = "prov-1",
        RepoProviderConfigId = "repo-1",
        InitiatedBy = "test",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = "dotnet",
        TimeoutSeconds = 3600,
        // Old schema: ProviderConfigs != null
        ProviderConfigs =
        [
            new ProviderConfig
            {
                Id = "repo-1",
                Kind = ProviderKind.Repository,
                DisplayName = "Test Repo",
                ProviderType = "GitHub",
                SteeringContent = steeringContent
            }
        ],
        RepoSteeringContent = steeringContent,
        QualityGateConfigs = [],
        ReviewerConfigs = [],
        McpServers = [],
        PipelineConfiguration = new PipelineConfiguration(),
    };

    private static JobDistributionRequest MakeMinimalRequest() => new()
    {
        IssueIdentifier = new IssueIdentifier("owner/repo#42"),
        IssueProviderConfigId = "prov-1",
        RepoProviderConfigId = "repo-1",
        InitiatedBy = "test",
        TaskType = WorkItemTaskType.Implementation,
        AgentSelector = "dotnet",
        TimeoutSeconds = 3600,
        // New schema: PayloadSchemaVersion = 1 (set by BuildMinimalPayload)
        PayloadSchemaVersion = 1,
    };

    // ── Fake AssignmentEnricher ───────────────────────────────────────────────────

    /// <summary>
    /// Test stub for AssignmentEnricher. Uses the protected logger-only constructor so
    /// real dependencies (DispatchInfrastructure etc.) are not needed.
    /// Overrides the virtual EnrichAsync to control behavior in tests.
    /// </summary>
    private sealed class FakeAssignmentEnricher : AssignmentEnricher
    {
        private readonly Func<JobDistributionRequest, PipelineProject, Task<EnrichmentResult>> _enrich;
        public int CallCount { get; private set; }

        /// <summary>
        /// A null request from <paramref name="enrich"/> is <see cref="EnrichmentResult.Unavailable"/>. A request gets the agent
        /// config Id the real enricher always sets (spec 053: the claim builds the agent config from the route).
        /// </summary>
        public FakeAssignmentEnricher(
            Func<JobDistributionRequest, PipelineProject, Task<JobDistributionRequest?>> enrich,
            Serilog.ILogger? logger = null)
            : this(async (identity, project) => await enrich(identity, project) is { } request
                ? (EnrichmentResult)new EnrichmentResult.Enriched(request with { AgentProviderConfigId = request.AgentProviderConfigId ?? "test-agent-config" })
                : EnrichmentResult.Unavailable.Instance, logger)
        {
        }

        public FakeAssignmentEnricher(
            Func<JobDistributionRequest, PipelineProject, Task<EnrichmentResult>> enrich,
            Serilog.ILogger? logger = null)
            : base(logger ?? Serilog.Log.Logger) // logger-only protected ctor; real deps unused (EnrichAsync overridden)
        {
            _enrich = enrich;
        }

        public override async Task<EnrichmentResult> EnrichAsync(
            JobDistributionRequest identity, PipelineProject project, CancellationToken ct)
        {
            CallCount++;
            return await _enrich(identity, project);
        }
    }

    /// <summary>
    /// Test stub that throws a configurable exception from EnrichAsync.
    /// Used to verify that transient enrichment failures cause GetAssignment to return 503.
    /// </summary>
    private sealed class ThrowingAssignmentEnricher : AssignmentEnricher
    {
        private readonly Exception _exception;
        public int CallCount { get; private set; }

        public ThrowingAssignmentEnricher(Exception exception)
            : base(Serilog.Log.Logger)
        {
            _exception = exception;
        }

        public override Task<EnrichmentResult> EnrichAsync(
            JobDistributionRequest identity, PipelineProject project, CancellationToken ct)
        {
            CallCount++;
            throw _exception;
        }
    }

    [Fact]
    public async Task GetAssignment_RunIdMatchesWorkItemId()
    {
        // ARRANGE
        var dbName = $"GetAssignment-RunId-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var payloadJson = JsonSerializer.Serialize(MakeMinimalRequest(), PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);
        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT: JobId in returned message matches the WorkItem GUID
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.JobId.Should().Be(id.ToString(), "RunId/JobId must match WorkItemEntity.Id for hub routing");
    }

    // ── New minimal-payload path (ProviderConfigs == null, fresh fetch) ─────────

    // TODO: [WARNING] No test covers the acceptance criterion "Tokens in ProviderConfigs are
    // freshly vended at assignment time (not expired snapshots)." There is no test that simulates
    // an old-schema work item with expired tokens and confirms the new-schema path returns freshly-
    // vended tokens, nor one that verifies the enricher receives the correct RepoProviderConfigId
    // and IssueProviderConfigId so token-vending is attempted for the right providers.

    [Fact]
    public async Task GetAssignment_MinimalPayload_CallsEnricherForFreshData()
    {
        // ARRANGE: seed with new-schema minimal payload (ProviderConfigs == null)
        var dbName = $"GetAssignment-MinimalPayload-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var minimalPayload = MakeMinimalRequest();
        var payloadJson = JsonSerializer.Serialize(minimalPayload, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        const string freshSteering = "fresh-steering-from-db";
        var enrichedRequest = minimalPayload with
        {
            ProviderConfigs =
            [
                new ProviderConfig
                {
                    Id = "repo-1",
                    Kind = ProviderKind.Repository,
                    DisplayName = "Test",
                    ProviderType = "GitHub"
                }
            ],
            RepoSteeringContent = freshSteering,
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        };

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(enrichedRequest));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT: 200 returned, enricher called once, fresh steering in response
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull("minimal-payload work item should return 200 OK after enrichment");
        enricher.CallCount.Should().Be(1, "new-schema payload (ProviderConfigs == null) must trigger enricher");
        okResult!.Value!.RepoSteeringContent.Should().Be(freshSteering,
            "RepoSteeringContent should reflect the freshly-fetched value from AssignmentEnricher");
    }

    [Fact]
    public async Task GetAssignment_MinimalPayload_RunIdMatchesWorkItemId()
    {
        // ARRANGE
        var dbName = $"GetAssignment-MinimalRunId-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var minimalPayload = MakeMinimalRequest();
        var payloadJson = JsonSerializer.Serialize(minimalPayload, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        // Enricher that returns enriched request
        var enrichedRequest = minimalPayload with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration()
        };
        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(enrichedRequest));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT: JobId matches WorkItem ID even after enrichment
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.JobId.Should().Be(id.ToString(),
            "JobId/RunId must always match WorkItemEntity.Id regardless of payload schema");
    }

    [Fact]
    public async Task GetAssignment_MinimalPayload_EnricherThrows_Returns503()
    {
        // ARRANGE: enricher throws a transient exception (DB timeout, provider failure, etc.)
        var dbName = $"GetAssignment-EnricherThrows-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var minimalPayload = MakeMinimalRequest();
        var payloadJson = JsonSerializer.Serialize(minimalPayload, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        // Enricher that throws a transient exception (simulates DB timeout, provider failure, etc.)
        var enricher = new ThrowingAssignmentEnricher(new InvalidOperationException("DB timeout"));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT: 503 returned — agent must retry rather than proceed with an invalid job spec
        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>()
            .Which.StatusCode.Should().Be(503,
                "enrichment failure must return 503 so the agent retries rather than using an identity-only payload");
        // TODO: [WARNING] CallCount on ThrowingAssignmentEnricher is never asserted here. Add:
        //   enricher.CallCount.Should().Be(1, "enricher must be invoked exactly once before the 503 is returned");
        // to confirm the 503 originates from the enricher call and not an earlier guard.
        // TODO: [WARNING] ProblemDetails content is not asserted. A regression that returned a bare 503 with
        // no body or leaked the internal exception message would not be caught. Add:
        //   ((Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult)result).ProblemDetails.Detail
        //       .Should().Be("Assignment enrichment failed; please retry.");
    }

    [Fact]
    public async Task GetAssignment_MinimalPayload_EnricherReturnsNull_Returns503()
    {
        // ARRANGE: enricher returns null (no agent profile matched the selector — permanent config failure)
        var dbName = $"GetAssignment-EnricherNull-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var minimalPayload = MakeMinimalRequest();
        var payloadJson = JsonSerializer.Serialize(minimalPayload, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        // Enricher that returns null (simulates no profile matched — permanent failure)
        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(null));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT: 503 returned — degraded identity-only 200 must not be served
        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>()
            .Which.StatusCode.Should().Be(503,
                "null enrichment result (no profile matched) must return 503, not a degraded 200 with no configs");
        // TODO: [WARNING] The null-return and throw paths follow different internal code routes (null triggers
        // InvalidOperationException inside EnrichRequestAsync; throw propagates directly). Neither CallCount
        // nor ProblemDetails.Detail is asserted here. Add:
        //   ((Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult)result).ProblemDetails.Detail
        //       .Should().Be("Assignment enrichment failed; please retry.");
        // to prevent regressions in the problem body format.
    }

    [Fact]
    public async Task GetAssignment_MinimalPayload_WithoutEnricher_Returns503()
    {
        // ARRANGE: no AssignmentEnricher registered (null)
        var dbName = $"GetAssignment-NoEnricher-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var minimalPayload = MakeMinimalRequest();
        var payloadJson = JsonSerializer.Serialize(minimalPayload, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), assignmentEnricher: null);

        // ASSERT: an assignment without configs is never served (decisions.md payload invariant)
        var problem = result as Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult;
        problem.Should().NotBeNull("without an enricher the agent must retry, not run without configs");
        problem!.StatusCode.Should().Be(503);
    }

    // ── Terminal status → 410 ────────────────────────────────────────────────────

    [Theory]
    [InlineData(WorkItemStatus.Succeeded)]
    [InlineData(WorkItemStatus.Failed)]
    [InlineData(WorkItemStatus.Cancelled)]
    public async Task GetAssignment_TerminalStatus_Returns410(WorkItemStatus status)
    {
        var dbName = $"GetAssignment-Terminal-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var id = await SeedWorkItemAsync(dbFactory, status,
            JsonSerializer.Serialize(MakeFullRequest(), PipelineJsonOptions.Default));

        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), null);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.StatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(410);
    }

    [Fact]
    public async Task GetAssignment_NotFound_Returns404()
    {
        var dbName = $"GetAssignment-NotFound-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        var result = await WorkItemAgentEndpoints.GetAssignment(
            Guid.NewGuid(), dbFactory, CreateNullProjectStore(), null);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.NotFound>();
    }

    [Fact]
    public async Task GetAssignment_NullPayload_Returns404()
    {
        var dbName = $"GetAssignment-NullPayload-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson: null);

        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), null);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.NotFound>();
    }

    // ── Spec 053 DD6: a routing refusal fails the item (410); everything else is 503 ──────────

    private static WorkItemStatusTransitionService CreateStatusTransitions(IDbContextFactory<PipelineDbContext> dbFactory) =>
        new(new WorkItemTransitionService(dbFactory, NullLogger<WorkItemTransitionService>.Instance),
            new Mock<IRunLifecycleManager>().Object, NullLogger<WorkItemStatusTransitionService>.Instance, dbFactory);

    private static async Task<WorkItemEntity> ReadWorkItemAsync(IDbContextFactory<PipelineDbContext> dbFactory, Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
    }

    [Fact]
    public async Task GetAssignment_RoutingRefusal_FailsTheItemWithTheReason_AndAnswers410()
    {
        var dbFactory = CreateDbFactory($"GetAssignment-Refused-{Guid.NewGuid():N}");
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched,
            JsonSerializer.Serialize(MakeMinimalRequest(), PipelineJsonOptions.Default));
        const string text = "agent profile 'Kiro' no longer exists";
        var enricher = new FakeAssignmentEnricher((_, _) => Task.FromResult<EnrichmentResult>(
            new EnrichmentResult.Refused(AgentRouteRefusalReason.ProfileUnavailable, text)));

        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher, CreateStatusTransitions(dbFactory), CancellationToken.None);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.StatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status410Gone, "an agent of any release exits 0 on 410");
        var item = await ReadWorkItemAsync(dbFactory, id);
        item.Status.Should().Be(WorkItemStatus.Failed);
        item.ErrorMessage.Should().Be(text);
        item.FailureReason.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task GetAssignment_RoutingRefusal_WithoutATransitionService_Answers503_AndLeavesTheItemDispatched()
    {
        // A 410 makes the agent exit; without the transition the item would sit Dispatched until the sweep.
        var dbFactory = CreateDbFactory($"GetAssignment-RefusedNoTransitions-{Guid.NewGuid():N}");
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched,
            JsonSerializer.Serialize(MakeMinimalRequest(), PipelineJsonOptions.Default));
        var enricher = new FakeAssignmentEnricher((_, _) => Task.FromResult<EnrichmentResult>(
            new EnrichmentResult.Refused(AgentRouteRefusalReason.ProfileUnavailable, "agent profile 'Kiro' no longer exists")));

        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, CreateNullProjectStore(), enricher);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        (await ReadWorkItemAsync(dbFactory, id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    [Fact]
    public async Task GetAssignment_ARefusedItem_StaysFailed_AfterTheJobControllerReportsSucceededAndTheHubRunning()
    {
        var dbFactory = CreateDbFactory($"GetAssignment-RefusedStays-{Guid.NewGuid():N}");
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched,
            JsonSerializer.Serialize(MakeMinimalRequest(), PipelineJsonOptions.Default));
        var transitions = CreateStatusTransitions(dbFactory);
        var enricher = new FakeAssignmentEnricher((_, _) => Task.FromResult<EnrichmentResult>(
            new EnrichmentResult.Refused(AgentRouteRefusalReason.NoTool, "Job template dotnet,kiro of agent profile 'Kiro' has no providerType")));
        await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, CreateNullProjectStore(), enricher, transitions, CancellationToken.None);

        // The pod exits 0 on the 410, so the Job Controller reports Succeeded; an agent of the previous release may
        // have reported Running before it read the 410.
        await transitions.TransitionAsync(id, new WorkItemStatusRequest { Status = WorkItemStatus.Running }, CancellationToken.None);
        await transitions.TransitionAsync(id, new WorkItemStatusRequest { Status = WorkItemStatus.Succeeded }, CancellationToken.None);

        var item = await ReadWorkItemAsync(dbFactory, id);
        item.Status.Should().Be(WorkItemStatus.Failed, "a terminal item does not move again");
        item.FailureReason.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task GetAssignment_Unavailable_Answers503_AndLeavesTheItemDispatched()
    {
        var dbFactory = CreateDbFactory($"GetAssignment-Unavailable-{Guid.NewGuid():N}");
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched,
            JsonSerializer.Serialize(MakeMinimalRequest(), PipelineJsonOptions.Default));
        var enricher = new FakeAssignmentEnricher((_, _) => Task.FromResult<EnrichmentResult>(EnrichmentResult.Unavailable.Instance));

        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher, CreateStatusTransitions(dbFactory), CancellationToken.None);

        result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable, "the agent retries");
        (await ReadWorkItemAsync(dbFactory, id)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    // ── BuildMinimalPayload: confirm mutable config stripped ────────────────────

    [Fact]
    public void BuildMinimalPayload_StripsProviderConfigs()
    {
        var full = MakeFullRequest("some-steering");
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.ProviderConfigs.Should().BeNull("ProviderConfigs must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_ShouldKeepWhenAPersonQueuedTheWork()
    {
        var acceptedAt = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

        WorkItemEntityBuilder.BuildMinimalPayload(MakeFullRequest() with { AcceptedAt = acceptedAt }).AcceptedAt.Should().Be(acceptedAt);
    }

    [Fact]
    public void BuildMinimalPayload_StripsTheFallbackAgentConfig_Spec061DD6()
    {
        var full = MakeFullRequest() with
        {
            FallbackAgentConfig = new ProviderConfig
            {
                DisplayName = "fb",
                Kind = ProviderKind.Agent,
                ProviderType = ProviderTypes.ClaudeCode
            },
            FallbackCredential = "claude-api-key"
        };

        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.FallbackAgentConfig.Should().BeNull("FallbackAgentConfig must be null in minimal payload");
        minimal.FallbackCredential.Should().BeNull("FallbackCredential must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_StripsRepoSteeringContent()
    {
        var full = MakeFullRequest("some-steering");
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.RepoSteeringContent.Should().BeNull("RepoSteeringContent must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_StripsQualityGateConfigs()
    {
        var full = MakeFullRequest();
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.QualityGateConfigs.Should().BeNull("QualityGateConfigs must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_StripsMcpServers()
    {
        var full = MakeFullRequest();
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.McpServers.Should().BeNull("McpServers must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_StripsIssueComments()
    {
        var full = MakeFullRequest() with
        {
            IssueComments =
            [
                new IssueComment { Body = "a comment", Author = "bob", CreatedAt = DateTime.UtcNow, Id = "c1" }
            ]
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.IssueComments.Should().BeNull("IssueComments must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_PreservesIdentityFields()
    {
        var runId = Guid.NewGuid().ToString();
        var full = MakeFullRequest() with
        {
            RunId = runId,
            BrainProviderConfigId = "brain-1",
            PipelineProviderConfigId = "pipeline-1",
            ProjectId = Guid.NewGuid(),
            ProjectName = "My Project",
            TraceContext = new Dictionary<string, string> { ["traceparent"] = "00-abc-def-01" }
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.IssueIdentifier.Value.Should().Be(full.IssueIdentifier.Value);
        minimal.IssueProviderConfigId.Should().Be(full.IssueProviderConfigId);
        minimal.RepoProviderConfigId.Should().Be(full.RepoProviderConfigId);
        minimal.BrainProviderConfigId.Should().Be(full.BrainProviderConfigId);
        minimal.PipelineProviderConfigId.Should().Be(full.PipelineProviderConfigId);
        minimal.RunId.Should().Be(runId);
        minimal.AgentSelector.Should().Be(full.AgentSelector);
        minimal.ProjectId.Should().Be(full.ProjectId);
        minimal.ProjectName.Should().Be(full.ProjectName);
        minimal.InitiatedBy.Should().Be(full.InitiatedBy);
        minimal.TaskType.Should().Be(full.TaskType);
        minimal.RunType.Should().Be(full.RunType);
        minimal.TimeoutSeconds.Should().Be(full.TimeoutSeconds);
        minimal.TraceContext.Should().NotBeNull();
        // TODO: [WARNING] NotBeNull does not verify the trace context payload is actually preserved.
        // TraceContext is non-reconstructable (W3C spans are closed at assignment time). Add:
        //   minimal.TraceContext!["traceparent"].Should().Be("00-abc-def-01");
        // TODO: [WARNING] Missing assertion for ResolvedProfileId. The issue requirement says
        // "BuildMinimalPayload: keeps ResolvedProfileId". Add:
        //   minimal.ResolvedProfileId.Should().Be(full.ResolvedProfileId,
        //       "ResolvedProfileId must be stored in the minimal payload so claim-time enrichment
        //        can use it without falling back to selector-based resolution");
        // Without this assertion, accidentally re-adding ResolvedProfileId to the omitted list
        // in BuildMinimalPayload would go undetected by CI.
    }

    [Fact]
    public void BuildMinimalPayload_KeepsTheConsolidationTemplateName_ForTheQueueAndTheRequeue()
    {
        var full = MakeFullRequest() with
        {
            ConsolidationTemplateId = "template-1",
            ConsolidationTemplateName = "My repository",
        };

        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.ConsolidationTemplateId.Should().Be("template-1");
        minimal.ConsolidationTemplateName.Should().Be("My repository", "BuildMinimalPayload is an allow-list: a member it does not name is lost");
    }

    [Fact]
    public void BuildMinimalPayload_PreservesReviewSpecificIdentityFields()
    {
        var full = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("owner/repo#99"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Review,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            LinkedPullRequest = new LinkedPullRequest
            {
                Url = "https://example.com/pr/99",
                BranchName = "fix/foo",
                IsDraft = false,
                Number = 99
            },
            ReviewPrTargetBranch = "main",
            ReviewPrDescription = "Fix the bug",
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = true,
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.LinkedPullRequest.Should().NotBeNull();
        minimal.LinkedPullRequest!.Url.Should().Be("https://example.com/pr/99");
        minimal.ReviewPrTargetBranch.Should().Be("main");
        minimal.ReviewPrDescription.Should().Be("Fix the bug");
        minimal.ReviewPrAuthor.Should().Be("alice");
        minimal.ReviewPrAuthorVerified.Should().BeTrue("BuildMinimalPayload is an allow-list: a member it does not name is lost");
        // TODO: [WARNING] No test verifies that consolidation identity fields are preserved:
        // ConsolidationRunType, ConsolidationTemplateId, AutoDispatch,
        // ProjectContext (decomposition), and LinkedIssueContexts (review). These are all listed
        // in the issue as non-reconstructable identity fields. Add a separate test method for them.
    }

    [Fact]
    public void BuildMinimalPayload_ReviewPrAuthorVerified_SurvivesTheStoredJson()
    {
        // The default is false, so only a true value shows that the flag survives the builder and the stored JSON.
        var full = MakeFullRequest() with
        {
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = true
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        var stored = JsonSerializer.Serialize(minimal, PipelineJsonOptions.Default);
        var result = WorkItemPayload.TryDeserialize(stored, out var deserialized);

        result.Should().BeTrue();
        deserialized!.ReviewPrAuthorVerified.Should().BeTrue("the flag is written to WorkItems.Payload and read back");
        deserialized.ReviewPrAuthor.Should().Be("alice");
    }

    [Fact]
    public void TryDeserialize_ReviewPayloadStoredBeforeTheField_ReadsFalse()
    {
        // Starts from true: a payload stored before the field has no key, and a default false would pass either way.
        var full = MakeFullRequest() with
        {
            TaskType = WorkItemTaskType.Review,
            RunType = PipelineRunType.Review,
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = true
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        var stored = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(minimal, PipelineJsonOptions.Default))!;
        stored.AsObject().Remove("reviewPrAuthorVerified").Should().BeTrue("the stored row must not have the new member");

        var result = WorkItemPayload.TryDeserialize(stored.ToJsonString(), out var deserialized);

        result.Should().BeTrue("a review queued before the field must still be readable");
        deserialized!.ReviewPrAuthor.Should().Be("alice");
        deserialized.ReviewPrAuthorVerified.Should().BeFalse("a missing flag reads as not verified");
    }

    [Fact]
    public void BuildMinimalPayload_PreservesConsolidationIdentityFields()
    {
        // ARRANGE: a consolidation request with all consolidation-specific identity fields set
        var full = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#1"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            ConsolidationRunType = CodingAgent.Pipeline.Models.ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateId = "tmpl-preserve-1",
            AutoDispatch = true,
        };

        // ACT
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        // ASSERT: all four non-reconstructable consolidation identity fields survive stripping
        minimal.TaskType.Should().Be(WorkItemTaskType.Consolidation,
            "TaskType must be preserved so the enricher can route to the consolidation path");
        minimal.ConsolidationRunType.Should().Be(CodingAgent.Pipeline.Models.ConsolidationRunType.RefactoringDetection,
            "ConsolidationRunType must be preserved — it determines which providers and scopes are resolved");
        minimal.ConsolidationTemplateId.Should().Be("tmpl-preserve-1",
            "ConsolidationTemplateId must be preserved — it is used to resolve repo/brain providers at assignment time");
        minimal.AutoDispatch.Should().BeTrue(
            "AutoDispatch must be preserved — it controls whether created issues are auto-dispatched");

        // Mutable config must still be stripped
        minimal.ProviderConfigs.Should().BeNull("ProviderConfigs must be null in minimal payload");
        minimal.PipelineConfiguration.Should().BeNull("PipelineConfiguration must be null in minimal payload");
        minimal.QualityGateConfigs.Should().BeNull("QualityGateConfigs must be null in minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_PreservesRefactoringFocus()
    {
        // RefactoringFocus must survive BuildMinimalPayload so the agent executor can filter phases.
        var full = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/refactoring-focus"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            ConsolidationRunType = CodingAgent.Pipeline.Models.ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateId = "tmpl-focus",
            RefactoringFocus = RefactoringScanFocus.Correctness,
        };

        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.RefactoringFocus.Should().Be(RefactoringScanFocus.Correctness,
            "RefactoringFocus must be preserved in the minimal payload so it reaches the executor");
    }

    [Fact]
    public void BuildMinimalPayload_IssueDetailRetainsIdentityButStripsBody()
    {
        var full = MakeFullRequest() with
        {
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "owner/repo#42",
                Title = "Fix the crash",
                Description = "A very long issue body that should NOT be stored in the payload",
                Labels = ["bug", "priority:high"]
            }
        };
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        // Title kept for display in GetPendingWorkItems
        minimal.IssueDetail.Should().NotBeNull();
        minimal.IssueDetail!.Title.Should().Be("Fix the crash");
        // Body stripped to avoid storing stale content
        minimal.IssueDetail.Description.Should().Be(string.Empty,
            "IssueDetail.Description must be stripped from minimal payload");
        // TODO: [WARNING] Labels stripping is not asserted. BuildMinimalPayload sets Labels = [].
        // Add: minimal.IssueDetail.Labels.Should().BeEmpty("Labels must be stripped from minimal payload");
    }

    [Fact]
    public void BuildMinimalPayload_KeepsTheIssueUrl()
    {
        const string issueUrl = "https://github.com/acme/repo/issues/42";
        var full = MakeFullRequest() with
        {
            IssueDetail = new IssueDetail
            {
                Identifier = "owner/repo#42",
                Title = "Fix the crash",
                Description = "body",
                Labels = [],
                IsAuthorVerified = false,
                Url = issueUrl
            }
        };

        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.IssueDetail.Should().NotBeNull();
        minimal.IssueDetail!.Url.Should().Be(issueUrl,
            "the stored issue keeps its URL so the Work page can link an in-flight row");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildMinimalPayload_KeepsIsAuthorVerified(bool isAuthorVerified)
    {
        var full = MakeFullRequest() with
        {
            IssueDetail = new IssueDetail
            {
                Identifier = "owner/repo#42",
                Title = "Fix the crash",
                Description = "body",
                Labels = [],
                IsAuthorVerified = isAuthorVerified
            }
        };

        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);

        minimal.IssueDetail!.IsAuthorVerified.Should().Be(isAuthorVerified,
            "the stored issue keeps the flag it was dispatched with, so a rebuild cannot flip it");
    }

    // ── BuildMinimalPayload: PayloadSchemaVersion ────────────────────────────────

    [Fact]
    public void BuildMinimalPayload_SetsPayloadSchemaVersion()
    {
        var full = MakeFullRequest("some-steering");
        var minimal = WorkItemEntityBuilder.BuildMinimalPayload(full);
        minimal.PayloadSchemaVersion.Should().Be(1,
            "BuildMinimalPayload must set PayloadSchemaVersion = 1 so GetAssignment can detect new-schema rows");
        // TODO: [WARNING] This test does not assert that PayloadSchemaVersion round-trips through JSON
        // serialization/deserialization. The discriminator only matters at read time (in GetAssignment),
        // so if PipelineJsonOptions.Default ever ignores or renames the field (e.g., via a
        // [JsonPropertyName] mismatch), this unit test would still pass while GetAssignment silently
        // falls back to the null-schema path. Add an explicit round-trip assertion:
        // var json = JsonSerializer.Serialize(minimal, PipelineJsonOptions.Default);
        // var deserialized = JsonSerializer.Deserialize<JobDistributionRequest>(json, PipelineJsonOptions.Default);
        // deserialized!.PayloadSchemaVersion.Should().Be(1, "PayloadSchemaVersion must survive JSON round-trip");
    }

    // ── Payload without PayloadSchemaVersion: fail closed ────────────────────────

    [Fact]
    public async Task GetAssignment_PayloadWithoutSchemaVersion_Returns503WithoutEnriching()
    {
        // ARRANGE: a payload without PayloadSchemaVersion can't be enriched, and the agent must
        // never receive an assignment without configs.
        var dbName = $"GetAssignment-NoSchema-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("owner/repo#42"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), enricher);

        // ASSERT
        var problem = result as Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult;
        problem.Should().NotBeNull("a payload without a schema version must fail closed");
        problem!.StatusCode.Should().Be(503);
        enricher.CallCount.Should().Be(0);
    }

    // ── InjectProjectSecretsAsync: consolidation template-ownership fallback ─────────

    // TODO: [WARNING] A test is missing for the case where a project's TemplateIds contains the
    // requested ConsolidationTemplateId but LoadAllTemplatesAsync returns an empty or mismatched
    // template list (i.e. the templateLookup.ContainsKey guard in InjectProjectSecretsAsync fires
    // false). Currently, no test exercises that guard in the false branch, so it is not clear
    // whether the guard is an intentional safeguard against orphaned TemplateIds references or
    // merely redundant. Add a test: project with TemplateIds=[templateId] but CreateProjectStore
    // called with an empty templates list — assert whether secrets are injected or withheld.

    /// <summary>
    /// Creates a project store stub that supports all three methods used by
    /// the consolidation fallback branch of InjectProjectSecretsAsync:
    /// LoadProjectsAsync, LoadAllTemplatesAsync, and GetProjectByIdAsync.
    /// </summary>
    // TODO: [WARNING] GetProjectByIdAsync is wired to return from the same in-memory list as
    // LoadProjectsAsync, making the two-step lookup (enumerate then re-fetch by ID) appear identical
    // in tests. In production these are separate store calls that could diverge: e.g., LoadProjectsAsync
    // may return lightweight projections without Secrets while GetProjectByIdAsync returns the full
    // document. A bug where GetProjectByIdAsync returned null or a stripped object for a project
    // that was just enumerated would not be detected by the current mock setup. Consider splitting
    // the mock so GetProjectByIdAsync uses a separate backing collection that can be configured
    // independently, or at minimum add a comment noting the assumed identity of the two return sets.
    private static IProjectStore CreateProjectStore(
        IReadOnlyList<PipelineProject> projects,
        IReadOnlyList<PipelineJobTemplate> templates)
    {
        var mock = new Mock<IProjectStore>();
        mock.Setup(ps => ps.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projects);
        mock.Setup(ps => ps.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates);
        mock.Setup(ps => ps.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProjectId id, CancellationToken _) => projects.FirstOrDefault(p => p.Id == id.Value));
        return mock.Object;
    }

    private static PipelineJobTemplate MakeTemplate(string templateId) => new()
    {
        Id = templateId,
        Name = "Test Template",
        IssueProviderId = "prov-1",
        RepoProviderId = "repo-1",
    };

    private static PipelineProject MakeProject(string projectId, string templateId, Dictionary<string, string>? secrets = null) =>
        new()
        {
            Id = projectId,
            Name = "Test Project",
            Enabled = true,
            TemplateIds = [templateId],
            Secrets = secrets,
        };

    [Fact]
    public async Task GetAssignment_NullProjectId_WithConsolidationTemplateId_OwningProjectHasSecrets_InjectsSecrets()
    {
        // ARRANGE: consolidation work item with no ProjectId but a template whose owning project has secrets
        var dbName = $"InjectSecrets-TemplateHasSecrets-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string templateId = "tmpl-with-secrets";
        const string projectId = "11110000-0000-0000-0000-000000000001";
        var expectedSecrets = new Dictionary<string, string> { ["MY_SECRET"] = "super-secret-value" };

        var project = MakeProject(projectId, templateId, expectedSecrets);
        var template = MakeTemplate(templateId);
        var projectStore = CreateProjectStore([project], [template]);

        // Consolidation minimal payload: ProjectId null, ConsolidationTemplateId set
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#1"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            PayloadSchemaVersion = 1,
            ConsolidationTemplateId = templateId,
            // ProjectId intentionally null — this is the bug scenario
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned and ProjectSecrets populated from owning project
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull("consolidation work item with a valid template should return 200 OK");
        // TODO: [WARNING] This test does not verify which code path supplied the secrets. If a future
        // regression injects secrets from a source other than InjectProjectSecretsAsync (e.g. the enricher
        // accidentally populates ProjectSecrets), the assertions below would still pass as long as the
        // secret value matches. Consider verifying enricher.CallCount == 1 to confirm enrichment ran, and
        // asserting that the mock's LoadProjectsAsync and GetProjectByIdAsync were each called exactly once,
        // so the test fails if secrets are injected by a different mechanism.
        okResult!.Value!.ProjectSecrets.Should().NotBeNull(
            "ProjectSecrets must be injected from the owning project when ConsolidationTemplateId is set");
        okResult.Value.ProjectSecrets.Should().ContainKey("MY_SECRET",
            "the owning project's secret must be present in ProjectSecrets");
        okResult.Value.ProjectSecrets!["MY_SECRET"].Should().Be("super-secret-value",
            "the secret value must match the owning project's configured secret");
    }

    [Fact]
    public async Task GetAssignment_NullProjectId_WithConsolidationTemplateId_OwningProjectNoSecrets_ReturnsUnchanged()
    {
        // ARRANGE: consolidation work item, template found, owning project exists but has no secrets
        var dbName = $"InjectSecrets-NoSecrets-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string templateId = "tmpl-no-secrets";
        const string projectId = "22220000-0000-0000-0000-000000000002";

        var project = MakeProject(projectId, templateId, secrets: null);
        var template = MakeTemplate(templateId);
        var projectStore = CreateProjectStore([project], [template]);

        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#2"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            PayloadSchemaVersion = 1,
            ConsolidationTemplateId = templateId,
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, ProjectSecrets null (owning project has no secrets)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        // TODO: [WARNING] This test only covers the Secrets = null case. The { Count: > 0 } pattern
        // guard in InjectProjectSecretsAsync also applies to empty-dict (Secrets = new Dictionary<string, string>()).
        // The direct-path has a parallel test (GetAssignment_NonNullProjectId_ProjectHasEmptySecrets_ReturnsUnchanged)
        // that covers the empty-dict case, but the consolidation path has no equivalent. Add a test:
        // MakeProject with secrets: new Dictionary<string, string>() to confirm the empty-dict case also
        // returns ProjectSecrets = null via the consolidation fallback.
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "no secrets should be injected when the owning project has no secrets configured");
    }

    [Fact]
    public async Task GetAssignment_NullProjectId_WithConsolidationTemplateId_TemplateNotFound_ReturnsUnchanged()
    {
        // ARRANGE: consolidation work item, but the template ID is not in any project's TemplateIds
        var dbName = $"InjectSecrets-TemplateNotFound-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string projectId = "33330000-0000-0000-0000-000000000003";
        // Project has a different template — "tmpl-request-id" is not in TemplateIds
        var project = MakeProject(projectId, "tmpl-different", new Dictionary<string, string> { ["KEY"] = "val" });
        var template = MakeTemplate("tmpl-different");
        var projectStore = CreateProjectStore([project], [template]);

        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#3"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            PayloadSchemaVersion = 1,
            ConsolidationTemplateId = "tmpl-request-id",
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, no secrets (template not found in any project)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "no secrets should be injected when the ConsolidationTemplateId is not found in any project");
    }

    [Fact]
    public async Task GetAssignment_NullProjectId_WithConsolidationTemplateId_OwningProjectDisabled_ReturnsUnchanged()
    {
        // ARRANGE: consolidation work item, template exists, but the owning project is disabled
        var dbName = $"InjectSecrets-ProjectDisabled-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string templateId = "tmpl-disabled-owner";
        const string projectId = "44440000-0000-0000-0000-000000000004";

        // Disabled project — should be skipped during the lookup
        var disabledProject = new PipelineProject
        {
            Id = projectId,
            Name = "Disabled Project",
            Enabled = false,
            TemplateIds = [templateId],
            Secrets = new Dictionary<string, string> { ["SECRET"] = "value" },
        };
        var template = MakeTemplate(templateId);
        var projectStore = CreateProjectStore([disabledProject], [template]);

        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#4"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            PayloadSchemaVersion = 1,
            ConsolidationTemplateId = templateId,
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, no secrets (disabled project is skipped)
        // TODO: [WARNING] This test seeds only one project (disabled) with no other enabled projects.
        // Because the store's project list is [disabledProject] and disabledProject.Enabled = false,
        // the Where(p => p.Enabled) filter in InjectProjectSecretsAsync produces an empty enumeration —
        // the loop body never executes at all. The test therefore passes whether the disabled-project
        // guard is working correctly or whether the filter clause is absent entirely; in either case
        // no candidate is visited and ProjectSecrets = null. To distinguish "disabled project skipped"
        // from "loop not entered", add a second enabled project in the store that does NOT own the
        // template, confirming the loop traversed at least one enabled candidate without a match, and
        // that the disabled project was genuinely bypassed rather than merely not evaluated.
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "secrets from a disabled project must not be injected — disabled projects are not eligible owners");
    }

    [Fact]
    public async Task GetAssignment_NullProjectId_NullConsolidationTemplateId_ReturnsUnchanged()
    {
        // ARRANGE: global consolidation run — ProjectId null AND ConsolidationTemplateId null
        var dbName = $"InjectSecrets-GlobalConsolidation-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string projectId = "55550000-0000-0000-0000-000000000005";
        var project = MakeProject(projectId, "tmpl-global", new Dictionary<string, string> { ["SECRET"] = "value" });
        var template = MakeTemplate("tmpl-global");
        var projectStore = CreateProjectStore([project], [template]);

        // Global consolidation: no ConsolidationTemplateId
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("consolidation/run#5"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "loop",
            TaskType = WorkItemTaskType.Consolidation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            PayloadSchemaVersion = 1,
            ConsolidationTemplateId = null,
            // ProjectId null, ConsolidationTemplateId null — global run
        };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, no secrets (global consolidation — no template ownership to resolve)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "global consolidation runs (null ConsolidationTemplateId) must not have secrets injected");
    }

    [Fact]
    public async Task GetAssignment_NonNullProjectId_ProjectHasSecrets_InjectsSecrets()
    {
        // ARRANGE: regular work item with a non-null ProjectId pointing to a project with secrets
        var dbName = $"InjectSecrets-RegularWithSecrets-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        var projectId = Guid.NewGuid();
        var project = new PipelineProject
        {
            Id = projectId.ToString(),
            Name = "Project With Secrets",
            Enabled = true,
            TemplateIds = [],
            Secrets = new Dictionary<string, string> { ["REPO_TOKEN"] = "abc123", ["API_KEY"] = "xyz" },
        };
        var projectStore = CreateProjectStore([project], []);

        var request = MakeMinimalRequest() with { ProjectId = projectId };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, ProjectSecrets populated from project
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().NotBeNull(
            "ProjectSecrets must be injected for regular work items with a non-null ProjectId");
        okResult.Value.ProjectSecrets.Should().ContainKey("REPO_TOKEN");
        okResult.Value.ProjectSecrets.Should().ContainKey("API_KEY");
    }

    [Fact]
    public async Task GetAssignment_NonNullProjectId_ProjectWithNotifications_SendsOnlyTheSecrets()
    {
        const string canaryUrl = "https://discord.com/api/webhooks/223456789012345678/canary-assignment-webhook-token-9a4c";
        const string destinationName = "team-canary-assignment";
        const string overrideTitle = "canary-assignment-title-3d7f";
        var dbName = $"Assign-Notifications-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);
        var projectId = Guid.NewGuid();
        var project = MakeProject(projectId.ToString(), "tmpl-global",
            new Dictionary<string, string> { ["REPO_TOKEN"] = "abc123", ["API_KEY"] = "xyz" }) with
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
        var projectStore = CreateProjectStore([project], [MakeTemplate("tmpl-global")]);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched,
            JsonSerializer.Serialize(MakeMinimalRequest() with { ProjectId = projectId }, PipelineJsonOptions.Default));
        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [], QualityGateConfigs = [], ReviewerConfigs = [], McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().ContainKey("REPO_TOKEN").And.ContainKey("API_KEY");
        var json = JsonSerializer.Serialize(okResult.Value, PipelineJsonOptions.Default);
        json.Should().NotContain(canaryUrl).And.NotContain(destinationName).And.NotContain(overrideTitle);
    }

    [Fact]
    public async Task GetAssignment_NonNullProjectId_ProjectNotFound_ReturnsUnchanged()
    {
        // ARRANGE: regular work item with a non-null ProjectId, but project is not in the store
        var dbName = $"InjectSecrets-ProjectNotFound-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        // Empty store — no projects
        var projectStore = CreateProjectStore([], []);

        var request = MakeMinimalRequest() with { ProjectId = Guid.NewGuid() };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, no secrets (project not found)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "no secrets should be injected when the project is not found in the store");
    }

    [Fact]
    public async Task GetAssignment_NonNullProjectId_ProjectNotFound_LogsWarningWithProjectAndWorkItem()
    {
        // ARRANGE: the project was deleted after the work item was queued (issue #2639)
        var dbFactory = CreateDbFactory($"InjectSecrets-ProjectNotFoundWarning-{Guid.NewGuid():N}");
        var projectStore = CreateProjectStore([], []);
        var projectId = Guid.NewGuid();
        var payloadJson = JsonSerializer.Serialize(MakeMinimalRequest() with { ProjectId = projectId }, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var sink = new CapturingSink();
        var logger = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }), logger);

        // ACT
        await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: the run still starts without secrets, but operators can see why
        var warning = sink.Events.Should().ContainSingle(e => e.Level == Serilog.Events.LogEventLevel.Warning,
            "a missing project means the run goes out without ProjectSecrets, which must not be silent").Subject;
        warning.Properties["ProjectId"].ToString().Should().Contain(projectId.ToString());
        warning.Properties["JobId"].ToString().Should().Contain(id.ToString());
    }

    /// <summary>Collects log events written through a test-local Serilog logger.</summary>
    private sealed class CapturingSink : Serilog.Core.ILogEventSink
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<Serilog.Events.LogEvent> _events = new();

        public IReadOnlyCollection<Serilog.Events.LogEvent> Events => _events;

        public void Emit(Serilog.Events.LogEvent logEvent) => _events.Add(logEvent);
    }

    [Fact]
    public async Task GetAssignment_NonNullProjectId_ProjectHasEmptySecrets_ReturnsUnchanged()
    {
        // ARRANGE: regular work item, project found but secrets dict is empty
        var dbName = $"InjectSecrets-EmptySecrets-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        var projectId = Guid.NewGuid();
        var project = new PipelineProject
        {
            Id = projectId.ToString(),
            Name = "Project With Empty Secrets",
            Enabled = true,
            TemplateIds = [],
            Secrets = new Dictionary<string, string>(), // empty, not null
        };
        var projectStore = CreateProjectStore([project], []);

        var request = MakeMinimalRequest() with { ProjectId = projectId };
        var payloadJson = JsonSerializer.Serialize(request, PipelineJsonOptions.Default);
        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, payloadJson);

        var enricher = new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r with
        {
            ProviderConfigs = [],
            QualityGateConfigs = [],
            ReviewerConfigs = [],
            McpServers = [],
            PipelineConfiguration = new PipelineConfiguration(),
        }));

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(id, dbFactory, projectStore, enricher);

        // ASSERT: 200 returned, ProjectSecrets null (empty dict does not count as having secrets)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull();
        okResult!.Value!.ProjectSecrets.Should().BeNull(
            "no secrets should be injected when the project's Secrets dictionary is empty");
    }

    // ── Payload deserialization characterization (Issue #2776) ────────────────────
    // Guard tests documenting the behavioral changes introduced by centralizing
    // deserialization behind WorkItemPayload.TryDeserialize with PipelineJsonOptions.Lenient.

    [Fact]
    public async Task GetAssignment_PascalCasePayload_Returns200()
    {
        // ARRANGE: seed a work item with a hand-crafted PascalCase payload.
        // With PipelineJsonOptions.Default (case-sensitive), this payload would deserialize to null
        // → GetAssignment returned 404. With PipelineJsonOptions.Lenient it must return 200.
        // This test is a RED→GREEN characterization: it must fail before the fix and pass after.
        var dbName = $"GetAssignment-PascalCase-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        const string pascalCasePayload = """
            {
                "IssueIdentifier": "owner/repo#42",
                "IssueProviderConfigId": "prov-1",
                "RepoProviderConfigId": "repo-1",
                "InitiatedBy": "legacy-test",
                "PayloadSchemaVersion": 1,
                "TaskType": "Implementation",
                "AgentSelector": "dotnet",
                "TimeoutSeconds": 3600,
                "ProviderConfigs": [
                    {
                        "Id": "repo-1",
                        "Kind": "Repository",
                        "DisplayName": "Test Repo",
                        "ProviderType": "GitHub"
                    }
                ],
                "QualityGateConfigs": [],
                "ReviewerConfigs": [],
                "McpServers": [],
                "PipelineConfiguration": {}
            }
            """;

        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, pascalCasePayload);

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), new FakeAssignmentEnricher((r, p) => Task.FromResult<JobDistributionRequest?>(r)));

        // ASSERT: must return 200 (Lenient options parse PascalCase successfully)
        var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<JobAssignmentMessage>;
        okResult.Should().NotBeNull(
            "a PascalCase payload must be deserialized successfully with Lenient options and return 200");
        okResult!.Value!.InitiatedBy.Should().Be("legacy-test");
    }

    [Fact]
    public async Task GetAssignment_MalformedPayload_Returns404()
    {
        // ARRANGE: seed a work item with a malformed (corrupt) payload string.
        // Before the fix: JsonSerializer.Deserialize with Default options would throw JsonException → 500.
        // After the fix: TryDeserialize catches the exception → returns false → GetAssignment returns 404.
        var dbName = $"GetAssignment-Malformed-{Guid.NewGuid():N}";
        var dbFactory = CreateDbFactory(dbName);

        var id = await SeedWorkItemAsync(dbFactory, WorkItemStatus.Dispatched, "{garbage-json");

        // ACT
        var result = await WorkItemAgentEndpoints.GetAssignment(
            id, dbFactory, CreateNullProjectStore(), null);

        // ASSERT: 404 (not a 500)
        var notFoundResult = result as Microsoft.AspNetCore.Http.HttpResults.NotFound;
        notFoundResult.Should().NotBeNull(
            "a malformed payload must return 404, not throw a JsonException (500)");
    }

    [Fact]
    public void WorkItemPayload_TryDeserialize_PayloadStoredBeforeTheField_Succeeds()
    {
        // ARRANGE: the minimal payload BuildMinimalPayload wrote before IssueDetail had IsAuthorVerified:
        // an issueDetail object (identity and title only) without that member. C# `required` is enforced by
        // System.Text.Json, so without PipelineJsonOptions.Resolver this row would be unreadable and
        // GetAssignment would answer 404 for every work item queued before the upgrade.
        var request = new JobDistributionRequest
        {
            IssueIdentifier = new IssueIdentifier("owner/repo#42"),
            IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1",
            InitiatedBy = "test",
            TaskType = WorkItemTaskType.Implementation,
            AgentSelector = "dotnet",
            TimeoutSeconds = 3600,
            IssueDetail = new IssueDetail
            {
                Identifier = "owner/repo#42",
                Title = "Fix the crash",
                Description = string.Empty,
                Labels = [],
                IsAuthorVerified = true
            }
        };
        var stored = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(request, PipelineJsonOptions.Default))!;
        stored["issueDetail"]!.AsObject().Remove("isAuthorVerified").Should().BeTrue("the stored row must not have the new member");

        // ACT
        var result = WorkItemPayload.TryDeserialize(stored.ToJsonString(), out var deserialized);

        // ASSERT
        result.Should().BeTrue("a payload stored before the field must still be readable");
        deserialized!.IssueDetail.Should().NotBeNull();
        deserialized.IssueDetail!.Title.Should().Be("Fix the crash");
        deserialized.IssueDetail.IsAuthorVerified.Should().BeFalse("a missing flag reads as not verified");
    }

    // ── Infrastructure: PipelineDbContext in-memory subclass ──────────────────────

    private sealed class TestableDbContext : PipelineDbContext
    {
        public TestableDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var rowVersionProp = entityType.FindProperty("RowVersion");
                if (rowVersionProp != null)
                {
                    rowVersionProp.IsConcurrencyToken = false;
                    rowVersionProp.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var indexesToRemove = entityType.GetIndexes()
                    .Where(i => i.GetFilter() != null)
                    .ToList();
                foreach (var index in indexesToRemove)
                    entityType.RemoveIndex(index);
            }
        }
    }
}
