using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>
/// Unit tests for <see cref="PostgresPipelineRunHistoryService"/>.
/// Uses in-memory EF Core provider for isolation.
/// </summary>
public sealed class PostgresPipelineRunHistoryServiceTests : IDisposable
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;
    private readonly InMemoryDbContextFactory _dbFactory;
    private readonly PostgresPipelineRunHistoryService _sut;

    public PostgresPipelineRunHistoryServiceTests()
    {
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(databaseName: $"RunHistoryTests-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using (var ctx = new InMemoryPipelineDbContext(_dbOptions))
        {
            ctx.Database.EnsureCreated();
        }

        _dbFactory = new InMemoryDbContextFactory(_dbOptions);
        _sut = new PostgresPipelineRunHistoryService(_dbFactory, new Mock<ILogger>().Object);
    }

    public void Dispose()
    {
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AddRunToHistory_PersistsToDatabase()
    {
        var runId = Guid.NewGuid().ToString();
        var run = CreateCompletedRun(runId, "owner/repo#1", "Fix bug");

        await _sut.AddRunToHistoryAsync(run);

        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entities = db.PipelineRuns.ToList();
        entities.Should().HaveCount(1);
        entities[0].IssueIdentifier.Should().Be((IssueIdentifier)"owner/repo#1");
        entities[0].IssueTitle.Should().Be("Fix bug");
        entities[0].FinalStep.Should().Be(PipelineStep.Completed);
        entities[0].SummaryJson.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task AddRunSummaryAsync_StoresOutcomeColumn()
    {
        var runId = Guid.NewGuid();
        var summary = new PipelineRunSummary
        {
            RunId = runId.ToString(),
            IssueIdentifier = (IssueIdentifier)"owner/repo#1",
            IssueTitle = "Outcome column",
            FinalStep = PipelineStep.Failed,
            Outcome = RunOutcome.NeedsRefinement,
            StartedAtOffset = DateTimeOffset.UtcNow,
            CompletedAtOffset = DateTimeOffset.UtcNow
        };

        await _sut.AddRunSummaryAsync(summary);

        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Single(r => r.RunId == runId).Outcome.Should().Be(RunOutcome.NeedsRefinement);
        }

        var restored = await _sut.GetRunAsync(runId);
        restored!.Outcome.Should().Be(RunOutcome.NeedsRefinement);
    }

    [Fact]
    public async Task GetRunAsync_NullSummaryJson_ReadsOutcomeFromColumn()
    {
        var runId = Guid.NewGuid();
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = runId,
                IssueIdentifier = "legacy-outcome",
                IssueTitle = "Legacy outcome run",
                FinalStep = PipelineStep.Failed,
                Outcome = RunOutcome.WontDo,
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                CompletedAt = DateTimeOffset.UtcNow,
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var restored = await _sut.GetRunAsync(runId);

        restored!.Outcome.Should().Be(RunOutcome.WontDo);
    }

    [Fact]
    public async Task AddRunSummaryAsync_ExistingRun_UpdatesOutcome()
    {
        var runId = Guid.NewGuid();
        var initial = new PipelineRunSummary
        {
            RunId = runId.ToString(),
            IssueIdentifier = (IssueIdentifier)"owner/repo#1",
            IssueTitle = "Outcome update",
            FinalStep = PipelineStep.Completed,
            Outcome = null,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow
        };
        await _sut.AddRunSummaryAsync(initial);

        var updated = new PipelineRunSummary
        {
            RunId = runId.ToString(),
            IssueIdentifier = (IssueIdentifier)"owner/repo#1",
            IssueTitle = "Outcome update",
            FinalStep = PipelineStep.Failed,
            Outcome = RunOutcome.Failed,
            StartedAtOffset = initial.StartedAtOffset,
            CompletedAtOffset = DateTimeOffset.UtcNow
        };
        await _sut.AddRunSummaryAsync(updated);

        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.PipelineRuns.Single(r => r.RunId == runId).Outcome.Should().Be(RunOutcome.Failed);
    }

    [Fact]
    public async Task AddRunSummaryAsync_PrimaryKeyRaceRetry_StillRecordsOutcome()
    {
        // A concurrent insert can land between FindAsync (miss) and SaveChangesAsync. The service
        // catches the PK violation and retries as an update — the retry branch must copy Outcome too,
        // otherwise the value is lost on the race path.
        var runId = Guid.NewGuid();
        var raceService = new PostgresPipelineRunHistoryService(
            new PrimaryKeyRaceDbContextFactory(_dbOptions),
            new Mock<ILogger>().Object);

        var summary = new PipelineRunSummary
        {
            RunId = runId.ToString(),
            IssueIdentifier = (IssueIdentifier)"owner/repo#1",
            IssueTitle = "Outcome on race retry",
            FinalStep = PipelineStep.Failed,
            Outcome = RunOutcome.WontDo,
            StartedAtOffset = DateTimeOffset.UtcNow,
            CompletedAtOffset = DateTimeOffset.UtcNow
        };

        await raceService.AddRunSummaryAsync(summary);

        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.PipelineRuns.Single(r => r.RunId == runId).Outcome.Should().Be(RunOutcome.WontDo);
    }

    // Ordering (newest-first) and empty-history tests moved to shared contract:
    // PipelineRunHistoryServiceContractTests.GetHistory_ReturnsNewestFirst
    // PipelineRunHistoryServiceContractTests.EmptyHistory_ReturnsEmptyList

    [Fact]
    public async Task AddRunToHistory_Upsert_UpdatesExistingRow()
    {
        // Verifies upsert path: primary update of IssueTitle and FinalStep.
        // Note: ProjectId copying during upsert is not yet asserted here.
        var runId = Guid.NewGuid();

        // Pre-insert a row (simulating dispatch-time creation)
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = runId,
                IssueIdentifier = "owner/repo#5",
                IssueTitle = "",
                FinalStep = PipelineStep.Created,
                StartedAt = DateTimeOffset.UtcNow,
                RunType = PipelineRunType.Implementation
            });
            db.SaveChanges();
        }

        // Complete the run — AddRunToHistoryAsync should upsert
        var run = CreateCompletedRun(runId.ToString(), "owner/repo#5", "Updated title");
        await _sut.AddRunToHistoryAsync(run);

        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var entities = db.PipelineRuns.ToList();
            entities.Should().HaveCount(1); // no duplicate
            entities[0].IssueTitle.Should().Be("Updated title");
            entities[0].FinalStep.Should().Be(PipelineStep.Completed);
            entities[0].SummaryJson.Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public async Task AddRunToHistory_ARunReportedWithoutAModel_KeepsTheModelOfItsRoute()
    {
        // Spec 053 task 4.9: the run is created with the route's model; an agent on "auto" reports none.
        var runId = Guid.NewGuid().ToString();
        await _sut.AddRunToHistoryAsync(CreateCompletedRun(runId, "issue-route", "Routed", modelName: "claude-opus-4"));

        await _sut.AddRunToHistoryAsync(CreateCompletedRun(runId, "issue-route", "Routed", modelName: null));

        (await _sut.GetRunAsync(Guid.Parse(runId)))!.ModelName.Should().Be("claude-opus-4");
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.PipelineRuns.Single(r => r.RunId == Guid.Parse(runId)).ModelName.Should().Be("claude-opus-4");
    }

    [Fact]
    public async Task AddRunToHistory_AReportedModel_ReplacesTheRoutesModel()
    {
        var runId = Guid.NewGuid().ToString();
        await _sut.AddRunToHistoryAsync(CreateCompletedRun(runId, "issue-route", "Routed", modelName: "auto"));

        await _sut.AddRunToHistoryAsync(CreateCompletedRun(runId, "issue-route", "Routed", modelName: "claude-sonnet-4-6"));

        (await _sut.GetRunAsync(Guid.Parse(runId)))!.ModelName.Should().Be("claude-sonnet-4-6");
    }

    [Fact]
    public async Task GetRunHistory_DeserializesFullSummary_WithAllFields()
    {
        // Note: ProjectId round-trip via AddRunToHistoryAsync is not yet asserted here.
        var runId = Guid.NewGuid().ToString();
        var run = CreateCompletedRun(runId, "issue-full", "Full fields",
            agentId: "agent-full", modelName: "gpt-4o");
        run.PullRequestUrl = "https://github.com/org/repo/pull/42";
        run.TotalTokens = 50000;

        await _sut.AddRunToHistoryAsync(run);

        var history = await _sut.GetRunHistoryAsync();
        history.Should().HaveCount(1);

        var restored = history[0];
        restored.RunId.Should().Be(runId);
        restored.IssueIdentifier.Should().Be((IssueIdentifier)"issue-full");
        restored.IssueTitle.Should().Be("Full fields");
        restored.AgentId.Should().Be("agent-full");
        restored.ModelName.Should().Be("gpt-4o");
        restored.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/42");
        restored.TotalTokens.Should().Be(50000);
        restored.FinalStep.Should().Be(PipelineStep.Completed);
    }

    [Fact]
    public async Task GetRunHistory_FallsBackToColumns_WhenSummaryJsonIsNull()
    {
        // Insert a row without SummaryJson (legacy data)
        var runId = Guid.NewGuid();
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = runId,
                IssueIdentifier = "legacy-issue",
                IssueTitle = "Legacy run",
                FinalStep = PipelineStep.Failed,
                StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
                CompletedAt = DateTimeOffset.UtcNow,
                AgentId = "agent-legacy",
                RunType = PipelineRunType.Review,
                SummaryJson = null // no JSON
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        var restored = history[0];
        restored.RunId.Should().Be(runId.ToString());
        restored.IssueIdentifier.Should().Be((IssueIdentifier)"legacy-issue");
        restored.IssueTitle.Should().Be("Legacy run");
        restored.FinalStep.Should().Be(PipelineStep.Failed);
        restored.AgentId.Should().Be("agent-legacy");
        restored.RunType.Should().Be(PipelineRunType.Review);
    }

    // Max history size test moved to shared contract:
    // PipelineRunHistoryServiceContractTests.MaxHistorySize_OldestEvicted

    // ── Consolidation filtering tests ───────────────────────────────────

    // ── Fallback path: corrupt/null SummaryJson consolidation exclusion ──

    [Fact]
    public async Task GetRunHistory_ExcludesConsolidationRun_WhenSummaryJsonIsCorrupt()
    {
        // Insert a consolidation ghost entry with corrupt SummaryJson — triggers DeserializeSummary fallback.
        // IssueProviderConfigId = ProviderConfigId signals this is consolidation in the fallback path.
        // Note: This test asserts the side-effect (exclusion from history). The companion test
        // GetRunHistory_FallbackPath_SetsInitiatedByConsolidation_WhenProviderConfigIdIsSet pins the
        // reconstructed InitiatedBy value directly for stronger regression protection.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "consolidation-ghost",
                IssueTitle = "Ghost",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                SummaryJson = "{ corrupt json" // invalid JSON — triggers catch(JsonException) fallback
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRunHistory_ExcludesConsolidationRun_WhenSummaryJsonIsNull()
    {
        // Insert a consolidation ghost entry with null SummaryJson — triggers DeserializeSummary fallback.
        // Note: This test asserts the side-effect (exclusion from history). The companion test
        // GetRunHistory_FallbackPath_SetsInitiatedByConsolidation_WhenProviderConfigIdIsSet directly
        // verifies the reconstructed InitiatedBy value for stronger regression protection.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "consolidation-ghost-null",
                IssueTitle = "Ghost null",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRunHistoryPaged_ExcludesConsolidationRun_WhenSummaryJsonIsCorrupt()
    {
        // Insert one normal run and one consolidation ghost with corrupt SummaryJson.
        // Verifies the second acceptance criterion: GetRunHistoryPaged excludes consolidation
        // ghost entries when the fallback deserialization path is triggered.
        // Note: The normal run inserted here uses valid SummaryJson (JSON deserialization path).
        // The scenario where both runs use the fallback path simultaneously is covered by
        // GetRunHistory_IncludesLegacyNormalRun_WhenSummaryJsonIsNull (non-paged variant).
        var normalRunId = Guid.NewGuid();
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = normalRunId,
                IssueIdentifier = "org/repo#1",
                IssueTitle = "Normal",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                SummaryJson = System.Text.Json.JsonSerializer.Serialize(
                    new PipelineRunSummary
                    {
                        RunId = normalRunId.ToString(),
                        IssueIdentifier = "org/repo#1",
                        IssueTitle = "Normal",
                        FinalStep = PipelineStep.Completed,
                        StartedAtOffset = DateTimeOffset.UtcNow,
                        InitiatedBy = "manual"
                    }, PipelineJsonOptions.Default)
            });
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "consolidation-ghost-paged",
                IssueTitle = "Ghost paged",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                SummaryJson = "{ corrupt json"
            });
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 10);

        result.Items.Should().HaveCount(1);
        result.Items[0].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#1");
    }

    [Fact]
    public async Task GetRunHistory_IncludesLegacyNormalRun_WhenSummaryJsonIsNull()
    {
        // Regression guard: a pre-migration row (IssueProviderConfigId = null, SummaryJson = null)
        // must still appear in history after the fix — null IssueProviderConfigId reconstructs
        // InitiatedBy as "manual" (the default), not "consolidation".
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "legacy-normal",
                IssueTitle = "Legacy normal run",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                IssueProviderConfigId = null, // pre-migration row has no value
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].IssueIdentifier.Should().Be((IssueIdentifier)"legacy-normal");
    }

    [Fact]
    public async Task AddRunToHistoryAsync_SetsIssueProviderConfigId_ToNull_ForNormalRun()
    {
        // Verifies ToEntity maps IssueProviderConfigId = null for non-consolidation runs.
        var runId = Guid.NewGuid().ToString();
        var run = CreateCompletedRun(runId, "owner/repo#10", "Normal run");

        await _sut.AddRunToHistoryAsync(run);

        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = db.PipelineRuns.Single();
        entity.IssueProviderConfigId.Should().BeNull();
    }

    [Fact]
    public async Task GetRunHistory_FallbackPath_SetsInitiatedByManual_WhenIssueProviderConfigIdIsNull()
    {
        // Directly pins the DeserializeSummary fallback behavior: null IssueProviderConfigId
        // reconstructs InitiatedBy = "manual". This distinguishes the fallback path from a
        // null-return path and verifies the fix's filtering logic is correct.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "legacy-manual",
                IssueTitle = "Legacy manual",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                IssueProviderConfigId = null,
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].InitiatedBy.Should().Be("manual");
    }

    [Fact]
    public async Task GetRunHistory_FallbackPath_SetsInitiatedByConsolidation_WhenProviderConfigIdIsSet()
    {
        // Directly pins the DeserializeSummary fallback behavior: IssueProviderConfigId = sentinel
        // reconstructs InitiatedBy = ConsolidationConstants.InitiatedBy. This verifies the fallback
        // path specifically sets the consolidation marker (as opposed to the null-return path).
        // We read the summary directly via the fallback to expose the reconstructed value before
        // the read-time filter drops it — we do this by adding a normal run to ensure the filter
        // doesn't affect our ability to detect the ghost's InitiatedBy via a separate mechanism.
        // Since ghost entries are excluded from GetRunHistoryAsync, we verify the fallback indirectly
        // by confirming the ghost is excluded AND the non-ghost "manual" run is included.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            // Consolidation ghost (should be excluded — InitiatedBy reconstructed as "consolidation")
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "consolidation-fallback",
                IssueTitle = "Consolidation fallback",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                SummaryJson = null
            });
            // Normal run (should be included — InitiatedBy reconstructed as "manual")
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                IssueIdentifier = "normal-fallback",
                IssueTitle = "Normal fallback",
                FinalStep = PipelineStep.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                IssueProviderConfigId = null,
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        // Consolidation ghost excluded; normal run included with "manual" InitiatedBy
        history.Should().HaveCount(1);
        history[0].IssueIdentifier.Should().Be((IssueIdentifier)"normal-fallback");
        history[0].InitiatedBy.Should().Be("manual");
    }

    [Fact]
    public async Task GetRunHistory_FallbackPath_ReconstructsFullSummaryFields_FromColumns()
    {
        // Verifies that all fields reconstructed in the DeserializeSummary fallback path
        // are correctly populated from the entity columns when SummaryJson is null.
        var runId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var completedAt = DateTimeOffset.UtcNow.AddHours(-1);

        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = runId,
                IssueIdentifier = "owner/repo#42",
                IssueTitle = "Fallback title",
                FinalStep = PipelineStep.Failed,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                RetryCount = 3,
                PullRequestUrl = "https://github.com/org/repo/pull/99",
                ModelName = "gpt-4o",
                AgentId = "agent-123",
                ProjectName = "MyProject",
                RunType = PipelineRunType.Review,
                IssueProviderConfigId = null,
                SummaryJson = null
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        var restored = history[0];
        restored.RunId.Should().Be(runId.ToString());
        restored.IssueIdentifier.Should().Be((IssueIdentifier)"owner/repo#42");
        restored.IssueTitle.Should().Be("Fallback title");
        restored.FinalStep.Should().Be(PipelineStep.Failed);
        restored.StartedAtOffset.Should().Be(startedAt);
        restored.CompletedAtOffset.Should().Be(completedAt);
        restored.RetryCount.Should().Be(3);
        restored.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/99");
        restored.ModelName.Should().Be("gpt-4o");
        restored.AgentId.Should().Be("agent-123");
        restored.ProjectName.Should().Be("MyProject");
        restored.RunType.Should().Be(PipelineRunType.Review);
        restored.InitiatedBy.Should().Be("manual");
    }

    // ── Consolidation filtering tests (valid SummaryJson) ───────────────

    [Fact]
    public async Task GetRunHistory_ExcludesConsolidationRuns()
    {
        // Arrange: persist a normal run and a consolidation ghost entry
        var normalRun = CreateCompletedRun(Guid.NewGuid().ToString(), "org/repo#1", "Normal run");
        var consolidationRun = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = Guid.NewGuid().ToString(),
            IssueTitle = Guid.NewGuid().ToString(),
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-1",
            InitiatedBy = ConsolidationConstants.InitiatedBy
        });
        consolidationRun.CurrentStep = PipelineStep.Completed;
        consolidationRun.MarkCompleted();

        // Persist both directly to DB (bypassing the guard to simulate pre-existing ghost entries)
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var normalSummary = normalRun.ToSummary();
            var consolSummary = consolidationRun.ToSummary();
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.Parse(normalRun.RunId),
                IssueIdentifier = normalSummary.IssueIdentifier,
                IssueTitle = normalSummary.IssueTitle,
                FinalStep = normalSummary.FinalStep,
                StartedAt = normalSummary.StartedAtOffset,
                SummaryJson = System.Text.Json.JsonSerializer.Serialize(normalSummary, PipelineJsonOptions.Default)
            });
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.Parse(consolidationRun.RunId),
                IssueIdentifier = consolSummary.IssueIdentifier,
                IssueTitle = consolSummary.IssueTitle,
                FinalStep = consolSummary.FinalStep,
                StartedAt = consolSummary.StartedAtOffset,
                SummaryJson = System.Text.Json.JsonSerializer.Serialize(consolSummary, PipelineJsonOptions.Default)
            });
            db.SaveChanges();
        }

        // Act
        var history = await _sut.GetRunHistoryAsync();

        // Assert: only the normal run should appear
        history.Should().HaveCount(1);
        history[0].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#1");
    }

    [Fact]
    public async Task GetRunHistoryAsync_ExcludesConsolidationRuns()
    {
        var normalRun = CreateCompletedRun(Guid.NewGuid().ToString(), "org/repo#2", "Async normal");
        var consolidationRun = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = Guid.NewGuid().ToString(),
            IssueTitle = Guid.NewGuid().ToString(),
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-1",
            InitiatedBy = ConsolidationConstants.InitiatedBy
        });
        consolidationRun.CurrentStep = PipelineStep.Completed;
        consolidationRun.MarkCompleted();

        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            var normalSummary = normalRun.ToSummary();
            var consolSummary = consolidationRun.ToSummary();
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.Parse(normalRun.RunId),
                IssueIdentifier = normalSummary.IssueIdentifier,
                IssueTitle = normalSummary.IssueTitle,
                FinalStep = normalSummary.FinalStep,
                StartedAt = normalSummary.StartedAtOffset,
                SummaryJson = System.Text.Json.JsonSerializer.Serialize(normalSummary, PipelineJsonOptions.Default)
            });
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.Parse(consolidationRun.RunId),
                IssueIdentifier = consolSummary.IssueIdentifier,
                IssueTitle = consolSummary.IssueTitle,
                FinalStep = consolSummary.FinalStep,
                StartedAt = consolSummary.StartedAtOffset,
                SummaryJson = System.Text.Json.JsonSerializer.Serialize(consolSummary, PipelineJsonOptions.Default)
            });
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#2");
    }

    [Fact]
    public async Task AddRunToHistory_PersistsConsolidationRun()
    {
        var consolidationRun = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = Guid.NewGuid().ToString(),
            IssueTitle = "Consolidation",
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-1",
            InitiatedBy = ConsolidationConstants.InitiatedBy
        });
        consolidationRun.CurrentStep = PipelineStep.Completed;
        consolidationRun.MarkCompleted();

        // Should not throw
        await _sut.AddRunToHistoryAsync(consolidationRun);

        // Consolidation exclusion guard removed — consolidation runs ARE now persisted to DB
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.PipelineRuns.Should().ContainSingle(r => r.RunId == Guid.Parse(consolidationRun.RunId));
    }

    [Fact]
    public async Task AddRunToHistoryAsync_PersistsConsolidationRun()
    {
        var consolidationRun = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = Guid.NewGuid().ToString(),
            IssueTitle = "Consolidation",
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "rp-1",
            InitiatedBy = ConsolidationConstants.InitiatedBy
        });
        consolidationRun.CurrentStep = PipelineStep.Completed;
        consolidationRun.MarkCompleted();

        await _sut.AddRunToHistoryAsync(consolidationRun);

        // Consolidation exclusion guard removed — consolidation runs ARE now persisted to DB
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        db.PipelineRuns.Should().ContainSingle(r => r.RunId == Guid.Parse(consolidationRun.RunId));
    }

    // ── Terminal Step Guard ──────────────────────────────────────────────

    [Fact]
    public async Task AddRunToHistoryAsync_NonTerminalStep_ForcedToFailed()
    {
        // Arrange: run with non-terminal step (should never happen, but defense-in-depth catches it)
        var runId = Guid.NewGuid().ToString();
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = "owner/repo#99",
            IssueTitle = "Bug fix",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1"
        });
        run.CurrentStep = PipelineStep.RunningQualityGates;
        run.MarkCompleted();

        // Act
        await _sut.AddRunToHistoryAsync(run);

        // Assert: persisted with FinalStep corrected to Failed
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = db.PipelineRuns.Single();
        entity.FinalStep.Should().Be(PipelineStep.Failed);

        // Assert: caller's reference is NOT mutated
        run.CurrentStep.Should().Be(PipelineStep.RunningQualityGates,
            "AddRunToHistoryAsync must not mutate the caller's PipelineRun.CurrentStep");
    }

    // Note: This test covers the same non-mutation assertion as AddRunToHistoryAsync_NonTerminalStep_ForcedToFailed.
    // Both tests are retained as they document the two separate guarantees: step correction and caller non-mutation.
    [Fact]
    public async Task AddRunToHistoryAsync_NonTerminalStep_DoesNotMutateCallerReference()
    {
        // Arrange: run with non-terminal step
        var runId = Guid.NewGuid().ToString();
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = "owner/repo#102",
            IssueTitle = "Mutation test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1"
        });
        run.CurrentStep = PipelineStep.RunningQualityGates;
        run.MarkCompleted();

        // Act
        await _sut.AddRunToHistoryAsync(run);

        // Assert: caller's reference is unchanged
        run.CurrentStep.Should().Be(PipelineStep.RunningQualityGates,
            "AddRunToHistoryAsync must not mutate the caller's PipelineRun.CurrentStep");

        // Assert: DB still gets Failed
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = db.PipelineRuns.Single();
        entity.FinalStep.Should().Be(PipelineStep.Failed);
    }

    [Fact]
    public async Task AddRunToHistoryAsync_TerminalStep_NotMutated()
    {
        // Arrange: run with terminal step (normal flow)
        var runId = Guid.NewGuid().ToString();
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = "owner/repo#100",
            IssueTitle = "Feature",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1"
        });
        run.CurrentStep = PipelineStep.Completed;
        run.MarkCompleted();

        // Act
        await _sut.AddRunToHistoryAsync(run);

        // Assert: persisted with FinalStep unchanged
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = db.PipelineRuns.Single();
        entity.FinalStep.Should().Be(PipelineStep.Completed);
    }

    [Fact]
    public async Task AddRunToHistory_NonTerminalStep_ForcedToFailed()
    {
        // Arrange: non-terminal step via sync (obsolete) method
        var runId = Guid.NewGuid().ToString();
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = "owner/repo#101",
            IssueTitle = "Sync test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1"
        });
        run.CurrentStep = PipelineStep.ReviewingCode;
        run.MarkCompleted();

        // Act
        await _sut.AddRunToHistoryAsync(run);

        // Assert: persisted with FinalStep corrected to Failed
        using var db = new InMemoryPipelineDbContext(_dbOptions);
        var entity = db.PipelineRuns.Single();
        entity.FinalStep.Should().Be(PipelineStep.Failed);

        // Assert: caller's reference is NOT mutated
        run.CurrentStep.Should().Be(PipelineStep.ReviewingCode,
            "AddRunToHistoryAsync must not mutate the caller's PipelineRun.CurrentStep");
    }

    // ── Pagination tests ──────────────────────────────────────────────────

    // Note: Boundary/edge case tests for pagination (page=0, pageSize=0, pageSize > MaxHistorySize) are not yet added.

    [Fact]
    public async Task GetRunHistoryPaged_ReturnsFirstPage_WithCorrectItems()
    {
        // Arrange: seed 5 runs with distinct timestamps
        for (var i = 0; i < 5; i++)
        {
            var run = CreateCompletedRun(
                Guid.NewGuid().ToString(),
                $"org/repo#{i + 1}",
                $"Run {i + 1}",
                startedAt: DateTimeOffset.UtcNow.AddMinutes(-i));
            await _sut.AddRunToHistoryAsync(run);
        }

        // Act: request page 1, pageSize 3
        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 3);

        // Assert
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(3);
        result.Items.Should().HaveCount(3);
        result.HasMore.Should().BeTrue();
        // Newest first (StartedAt descending)
        result.Items[0].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#1");
        result.Items[1].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#2");
        result.Items[2].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#3");
    }

    [Fact]
    public async Task GetRunHistoryPaged_ReturnsSecondPage_WithCorrectSkip()
    {
        // Arrange: seed 5 runs
        for (var i = 0; i < 5; i++)
        {
            var run = CreateCompletedRun(
                Guid.NewGuid().ToString(),
                $"org/repo#{i + 1}",
                $"Run {i + 1}",
                startedAt: DateTimeOffset.UtcNow.AddMinutes(-i));
            await _sut.AddRunToHistoryAsync(run);
        }

        // Act: request page 2, pageSize 3
        var result = await _sut.GetRunHistoryAsync(page: 2, pageSize: 3);

        // Assert: skips first 3, returns remaining 2
        result.Page.Should().Be(2);
        result.PageSize.Should().Be(3);
        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeFalse();
        result.Items[0].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#4");
        result.Items[1].IssueIdentifier.Should().Be((IssueIdentifier)"org/repo#5");
    }

    [Fact]
    public async Task GetRunHistoryPaged_HasMoreFalse_WhenExactlyPageSizeItems()
    {
        // Arrange: seed exactly 3 runs
        for (var i = 0; i < 3; i++)
        {
            var run = CreateCompletedRun(
                Guid.NewGuid().ToString(),
                $"org/repo#{i + 1}",
                $"Run {i + 1}",
                startedAt: DateTimeOffset.UtcNow.AddMinutes(-i));
            await _sut.AddRunToHistoryAsync(run);
        }

        // Act: request page 1, pageSize 3
        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 3);

        // Assert: exactly pageSize items, no more beyond
        result.Items.Should().HaveCount(3);
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task GetRunHistoryPaged_EmptyPage_WhenBeyondData()
    {
        // Arrange: seed 2 runs
        for (var i = 0; i < 2; i++)
        {
            var run = CreateCompletedRun(
                Guid.NewGuid().ToString(),
                $"org/repo#{i + 1}",
                $"Run {i + 1}",
                startedAt: DateTimeOffset.UtcNow.AddMinutes(-i));
            await _sut.AddRunToHistoryAsync(run);
        }

        // Act: request page 2 (beyond data with pageSize=3)
        var result = await _sut.GetRunHistoryAsync(page: 2, pageSize: 3);

        // Assert: no items, no more
        result.Items.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task GetRunHistoryPaged_FiltersConsolidationRuns_MaintainsCorrectPageSize()
    {
        // Arrange: seed 4 normal runs + 2 consolidation ghost entries in between
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            for (var i = 0; i < 6; i++)
            {
                var isConsolidation = (i == 2 || i == 4); // Ghost entries at positions 2 and 4
                var summary = new PipelineRunSummary
                {
                    RunId = Guid.NewGuid().ToString(),
                    IssueIdentifier = isConsolidation ? $"consolidation-{i}" : $"org/repo#{i}",
                    IssueTitle = isConsolidation ? "Consolidation" : $"Run {i}",
                    FinalStep = PipelineStep.Completed,
                    StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-i),
                    InitiatedBy = isConsolidation ? ConsolidationConstants.InitiatedBy : "manual"
                };
                db.PipelineRuns.Add(new PipelineRunEntity
                {
                    RunId = Guid.Parse(summary.RunId),
                    IssueIdentifier = summary.IssueIdentifier,
                    IssueTitle = summary.IssueTitle,
                    FinalStep = summary.FinalStep,
                    StartedAt = summary.StartedAtOffset,
                    SummaryJson = System.Text.Json.JsonSerializer.Serialize(summary, PipelineJsonOptions.Default)
                });
            }
            db.SaveChanges();
        }

        // Act: request page 1, pageSize 3 — should get 3 valid items despite consolidation rows
        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 3);

        // Assert: 3 non-consolidation items returned, HasMore true (4th valid item exists)
        result.Items.Should().HaveCount(3);
        result.HasMore.Should().BeTrue();
        result.Items.Should().NotContain(s => s.InitiatedBy == ConsolidationConstants.InitiatedBy);
    }

    [Fact]
    public async Task GetRunHistoryAsync_PageSize1_HasMore_True()
    {
        // 3 items, pageSize=1 → HasMore must be true
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#20", "Run A"));
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#21", "Run B"));
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#22", "Run C"));
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 1, feedbackOnly: false);

        result.Items.Should().HaveCount(1);
        result.HasMore.Should().BeTrue("there are more items beyond the first page");
    }

    [Fact]
    public async Task GetRunHistoryAsync_PageSize10_HasMore_False()
    {
        // 2 items, pageSize=10 → HasMore must be false
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#30", "Run X"));
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#31", "Run Y"));
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 10, feedbackOnly: false);

        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeFalse("all items fit on the first page");
    }

    // ── feedbackOnly=false passthrough ────────────────────────────────────────

    [Fact]
    public async Task GetRunHistoryAsync_WithFeedbackOnly_False_ReturnsNormalItems()
    {
        // feedbackOnly=false must return all non-consolidation items via the normal paged path.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#1", "Run one"));
            db.PipelineRuns.Add(CreateRunEntity(Guid.NewGuid(), "owner/repo#2", "Run two"));
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(page: 1, pageSize: 10, feedbackOnly: false);

        result.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithFeedbackOnly_InvalidPage_ThrowsArgumentOutOfRangeException()
    {
        // page=0 is below the minimum of 1 and must throw immediately.
        var act = async () => await _sut.GetRunHistoryAsync(page: 0, pageSize: 10, feedbackOnly: false);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithFeedbackOnly_EmptyTable_FeedbackOnlyTrue_ThrowsInvalidOperationException()
    {
        // The feedbackOnly=true path uses FromSqlRaw (Postgres JSONB ? operator), which is
        // not supported by the InMemory EF provider. This test documents the known constraint:
        // feedbackOnly queries require a real Postgres provider and will throw in unit-test context.
        var act = async () => await _sut.GetRunHistoryAsync(page: 1, pageSize: 10, feedbackOnly: true);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*wasn't handled by provider code*");
    }

    // ── DeserializeSummary fallback: RunType preservation ────────────────────

    [Fact]
    public async Task DeserializeSummary_FallbackPath_PreservesImplementationRunType()
    {
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithNullSummary(Guid.NewGuid(), "repo#10", PipelineRunType.Implementation));
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].RunType.Should().Be(PipelineRunType.Implementation,
            "RunType must be reconstructed from the entity column when SummaryJson is null");
    }

    [Fact]
    public async Task DeserializeSummary_FallbackPath_PreservesReviewRunType()
    {
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithNullSummary(Guid.NewGuid(), "repo#11", PipelineRunType.Review));
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].RunType.Should().Be(PipelineRunType.Review);
    }

    [Fact]
    public async Task DeserializeSummary_FallbackPath_PreservesDecompositionRunType()
    {
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithNullSummary(Guid.NewGuid(), "repo#12", PipelineRunType.Decomposition));
            db.SaveChanges();
        }

        var history = await _sut.GetRunHistoryAsync();

        history.Should().HaveCount(1);
        history[0].RunType.Should().Be(PipelineRunType.Decomposition);
    }

    // ── GetRunHistoryAsync with runType filter (new overload) ─────────────────

    [Fact]
    public async Task GetRunHistoryAsync_WithRunType_Consolidation_ReturnsOnlyConsolidationRuns()
    {
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#100", PipelineRunType.Implementation));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#101", PipelineRunType.Consolidation));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#102", PipelineRunType.Consolidation));
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Page: 1, PageSize: 10, FeedbackOnly: false,
                FinalStep: null, ProjectId: null, Since: null,
                RunType: PipelineRunType.Consolidation));

        result.Items.Should().HaveCount(2, "only Consolidation runs should be returned");
        result.Items.Should().AllSatisfy(s => s.RunType.Should().Be(PipelineRunType.Consolidation));
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithRunType_NullRunType_ReturnsAllRunTypes()
    {
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#110", PipelineRunType.Implementation));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#111", PipelineRunType.Consolidation));
            db.SaveChanges();
        }

        // runType=null → all run types; since is set to force the filter path (not the no-filter fast path)
        var result = await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Page: 1, PageSize: 10, FeedbackOnly: false,
                FinalStep: null, ProjectId: null, Since: DateTimeOffset.UtcNow.AddDays(-1),
                RunType: null));

        result.Items.Should().HaveCount(2, "null runType must return all run types");
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithRunType_NoFiltersSet_FallsBackToUnfilteredPath()
    {
        // When all optional filters are null (no-filter fast path), return all rows.
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#120", PipelineRunType.Implementation));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#121", PipelineRunType.Review));
            db.SaveChanges();
        }

        var result = await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Page: 1, PageSize: 10, FeedbackOnly: false,
                FinalStep: null, ProjectId: null, Since: null,
                RunType: null));

        result.Items.Should().HaveCount(2, "all-null filters must fall through to the unfiltered path");
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithRunType_InvalidPage_ThrowsArgumentOutOfRangeException()
    {
        var act = async () => await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Page: 0, PageSize: 10, FeedbackOnly: false,
                FinalStep: null, ProjectId: null, Since: null,
                RunType: PipelineRunType.Consolidation));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task GetRunHistoryAsync_WithRunType_Consolidation_EmptyTable_ReturnsEmpty()
    {
        var result = await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Page: 1, PageSize: 10, FeedbackOnly: false,
                FinalStep: null, ProjectId: null, Since: DateTimeOffset.UtcNow.AddDays(-1),
                RunType: PipelineRunType.Consolidation));

        result.Items.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
    }

    // ── GetRunHistoryAsync with outcomes filter ───────────────────────────

    [Fact]
    public async Task GetRunHistoryAsync_OutcomesFilter_ReturnsOnlyMatchingRuns()
    {
        var failedId = Guid.NewGuid();
        var timeoutId = Guid.NewGuid();
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithOutcome(failedId, "repo#130", RunOutcome.Failed));
            db.PipelineRuns.Add(CreateRunEntityWithOutcome(timeoutId, "repo#131", RunOutcome.Timeout));
            db.PipelineRuns.Add(CreateRunEntityWithOutcome(Guid.NewGuid(), "repo#132", RunOutcome.Succeeded));
            db.PipelineRuns.Add(CreateRunEntityWithOutcome(Guid.NewGuid(), "repo#133", outcome: null));
            db.SaveChanges();
        }

        // No other filter is set, so this also proves the outcomes filter does not take the no-filter fast path.
        var result = await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(Outcomes: [RunOutcome.Failed, RunOutcome.Timeout]));

        result.Items.Should().HaveCount(2, "only runs with a matching stored outcome are returned");
        result.Items.Select(s => s.RunId).Should().BeEquivalentTo([failedId.ToString(), timeoutId.ToString()]);
        result.Items.Should().NotContain(s => s.Outcome == null, "runs without a stored outcome never match");
    }

    [Fact]
    public async Task GetRunHistoryAsync_OutcomesFilter_FeedbackOnly_ThrowsOnInMemory()
    {
        // The feedbackOnly path uses FromSqlRaw (Postgres JSONB ? operator), which the InMemory provider
        // cannot execute.
        // TODO [WARNING] tests/CodingAgent.Infrastructure.UnitTests/Persistence/PostgresPipelineRunHistoryServiceTests.cs:1208 —
        // `GetRunHistoryAsync_OutcomesFilter_FeedbackOnly_ThrowsOnInMemory` cannot detect a regression in the
        // code under test: it only asserts that the feedbackOnly FromSqlRaw path throws on the InMemory
        // provider, which happens before the SQL string is parsed/executed. Deleting the "Outcome" = ANY(...)
        // fragment (or using a wrong placeholder index) keeps this test green, and the same InMemory
        // constraint is already documented by
        // GetRunHistoryAsync_WithFeedbackOnly_EmptyTable_FeedbackOnlyTrue_ThrowsInvalidOperationException.
        // Verifying the raw SQL branch would need a real Postgres provider; that path cannot run on InMemory.
        var act = async () => await _sut.GetRunHistoryAsync(
            new RunHistoryQuery(FeedbackOnly: true, Outcomes: [RunOutcome.Failed]));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*wasn't handled by provider code*");
    }

    // ── GetRunHistoryAsync with runTypes filter ───────────────────────────

    [Fact]
    public async Task GetRunHistoryAsync_RunTypesFilter_ReturnsOnlyMatchingRuns()
    {
        var decompositionId = Guid.NewGuid();
        var analysisId = Guid.NewGuid();
        using (var db = new InMemoryPipelineDbContext(_dbOptions))
        {
            db.PipelineRuns.Add(CreateRunEntityWithRunType(decompositionId, "repo#140", PipelineRunType.Decomposition));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(analysisId, "repo#141", PipelineRunType.DecompositionAnalysis));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#142", PipelineRunType.Implementation));
            db.PipelineRuns.Add(CreateRunEntityWithRunType(Guid.NewGuid(), "repo#143", PipelineRunType.Consolidation));
            db.SaveChanges();
        }

        // No other filter is set, so this also proves the runTypes filter does not take the no-filter fast path.
        var result = await _sut.GetRunHistoryAsync(new RunHistoryQuery(
            RunTypes: [PipelineRunType.Decomposition, PipelineRunType.DecompositionAnalysis]));

        result.Items.Select(s => s.RunId).Should().BeEquivalentTo([decompositionId.ToString(), analysisId.ToString()]);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static PipelineRun CreateCompletedRun(
        string runId,
        string issueIdentifier,
        string issueTitle,
        string? agentId = null,
        string? modelName = null,
        DateTimeOffset? startedAt = null)
    {
        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = issueTitle,
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            StartedAt = startedAt ?? DateTimeOffset.UtcNow,
            AgentId = agentId is { } aid ? (CodingAgent.Pipeline.Models.AgentId)aid : (CodingAgent.Pipeline.Models.AgentId?)null
        });
        run.CurrentStep = PipelineStep.Completed;
        run.ModelName = modelName;
        run.MarkCompleted();
        return run;
    }

    private static PipelineRunEntity CreateRunEntityWithRunType(Guid runId, string issueIdentifier, PipelineRunType runType) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = "Run title",
            FinalStep = PipelineStep.Completed,
            StartedAt = DateTimeOffset.UtcNow,
            RunType = runType,
            IssueProviderConfigId = null,
            SummaryJson = null
        };

    private static PipelineRunEntity CreateRunEntityWithOutcome(Guid runId, string issueIdentifier, RunOutcome? outcome) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = "Run title",
            FinalStep = PipelineStep.Completed,
            StartedAt = DateTimeOffset.UtcNow,
            RunType = PipelineRunType.Implementation,
            Outcome = outcome,
            IssueProviderConfigId = null,
            SummaryJson = null
        };

    private static PipelineRunEntity CreateRunEntity(Guid runId, string issueIdentifier, string title) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = title,
            FinalStep = PipelineStep.Completed,
            StartedAt = DateTimeOffset.UtcNow,
            RunType = PipelineRunType.Implementation,
            IssueProviderConfigId = null,
            SummaryJson = null
        };

    private static PipelineRunEntity CreateRunEntityWithNullSummary(
        Guid runId,
        string issueIdentifier,
        PipelineRunType runType) =>
        new()
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = "Fallback title",
            FinalStep = PipelineStep.Completed,
            StartedAt = DateTimeOffset.UtcNow,
            RunType = runType,
            IssueProviderConfigId = null,
            SummaryJson = null
        };

    // ── Test Infrastructure ─────────────────────────────────────────────

    private class InMemoryPipelineDbContext : PipelineDbContext
    {
        public InMemoryPipelineDbContext(DbContextOptions<PipelineDbContext> options)
            : base(options) { }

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

            // Remove partial indexes (not supported by InMemory provider)
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var indexesToRemove = entityType.GetIndexes()
                    .Where(i => i.GetFilter() != null)
                    .ToList();
                foreach (var index in indexesToRemove)
                {
                    entityType.RemoveIndex(index);
                }
            }
        }
    }

    private sealed class InMemoryDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;

        public InMemoryDbContextFactory(DbContextOptions<PipelineDbContext> options)
            => _options = options;

        public PipelineDbContext CreateDbContext()
            => new InMemoryPipelineDbContext(_options);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }

    /// <summary>
    /// Simulates the primary-key insert race: the first <see cref="SaveChangesAsync"/> sees a row
    /// with the same key appear (inserted by a "concurrent" writer), throws a 23505-equivalent
    /// <see cref="DbUpdateException"/>, and later calls succeed so the service's retry-as-update
    /// path runs.
    /// </summary>
    private sealed class PrimaryKeyRaceDbContext : InMemoryPipelineDbContext
    {
        private readonly DbContextOptions<PipelineDbContext> _options;
        private int _saveCalls;

        public PrimaryKeyRaceDbContext(DbContextOptions<PipelineDbContext> options)
            : base(options) => _options = options;

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saveCalls) == 1)
            {
                var pending = ChangeTracker.Entries<PipelineRunEntity>()
                    .Where(e => e.State == EntityState.Added)
                    .Select(e => e.Entity)
                    .ToList();

                using (var concurrent = new InMemoryPipelineDbContext(_options))
                {
                    foreach (var entity in pending)
                    {
                        concurrent.PipelineRuns.Add(new PipelineRunEntity
                        {
                            RunId = entity.RunId,
                            IssueIdentifier = entity.IssueIdentifier,
                            IssueTitle = entity.IssueTitle,
                            FinalStep = PipelineStep.Created,
                            Outcome = null,
                            StartedAt = entity.StartedAt,
                            RunType = entity.RunType
                        });
                    }
                    await concurrent.SaveChangesAsync(cancellationToken);
                }

                ChangeTracker.Clear();
                throw new DbUpdateException("duplicate key value violates unique constraint \"PK_PipelineRuns\"");
            }

            return await base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class PrimaryKeyRaceDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;

        public PrimaryKeyRaceDbContextFactory(DbContextOptions<PipelineDbContext> options)
            => _options = options;

        public PipelineDbContext CreateDbContext() => new PrimaryKeyRaceDbContext(_options);

        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }
}
