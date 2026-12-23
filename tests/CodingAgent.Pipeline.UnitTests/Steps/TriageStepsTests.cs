using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Tests for the triage steps: <see cref="WriteTriageContextStep"/>, <see cref="TriageInvestigationStep"/> and
/// <see cref="ReportTriageResultStep"/>.
/// </summary>
public sealed class TriageStepsTests : IDisposable
{
    private static readonly ILogger Logger = new Serilog.LoggerConfiguration().CreateLogger();

    private const string ValidResult = """
        {
          "verdict": "cause_found", "confidence": "high", "summary": "The worker acks before it updates the order.",
          "investigated": [ { "check": "Consumer", "where": "code · api", "result": "ack first" } ],
          "drafts": [ { "kind": "root_fix", "targetRepository": "checkout-api", "title": "Ack after the update", "body": "## Problem\nx" } ]
        }
        """;

    private readonly Mock<IAgentProvider> _agent = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly string _workspace;

    public TriageStepsTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), $"triage-step-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_workspace, ".agent"));

        _callbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>())).Returns(Task.CompletedTask);

        _agent.Setup(p => p.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true });
        _agent.Setup(p => p.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>())).ReturnsAsync("session");
        _agent.Setup(p => p.ProviderType).Returns(AgentProviderType.KiroCli);

        _issueOps.Setup(o => o.ReportTriageResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page());
        _issueOps.Setup(o => o.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
        GC.SuppressFinalize(this);
    }

    // ── WriteTriageContextStep ───────────────────────────────────────────────

    [Fact]
    public async Task WriteContext_WithoutReport_FailsTheRun()
    {
        var context = Context();
        context.Issue = null;

        var result = await new WriteTriageContextStep("ctx").ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task WriteContext_WritesTheReportAndTheTriageContext()
    {
        var context = Context();
        context.IssueComments = Enumerable.Range(1, 60)
            .Select(i => new IssueComment { Id = $"{i}", Author = "a", Body = $"comment {i}", CreatedAt = DateTime.UnixEpoch.AddMinutes(i) })
            .ToList();

        var result = await new WriteTriageContextStep("# Earlier attempts\n\nAttempt 1: inconclusive").ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var report = await File.ReadAllTextAsync(Path.Combine(_workspace, AgentWorkspacePaths.IssueContextFilePath));
        report.Should().Contain("Checkout returns 502").And.Contain("comment 60").And.NotContain("comment 10\n");
        (await File.ReadAllTextAsync(Path.Combine(_workspace, AgentWorkspacePaths.TriageContextFilePath)))
            .Should().Contain("Attempt 1: inconclusive");
    }

    [Fact]
    public async Task WriteTriageContext_OutsideCommentsAboveCap_KeepVerifiedOnes()
    {
        var events = new List<Serilog.Events.LogEvent>();
        var context = Context(logger: new Serilog.LoggerConfiguration().WriteTo.Sink(new ListSink(events)).CreateLogger());
        var verified = Enumerable.Range(1, 3)
            .Select(i => new IssueComment
            {
                Id = $"v{i}",
                Author = "maintainer",
                Body = $"inside {i}",
                IsVerified = true,
                CreatedAt = DateTime.UnixEpoch.AddMinutes(i)
            });
        var unverified = Enumerable.Range(1, 60)
            .Select(i => new IssueComment
            {
                Id = $"u{i}",
                Author = "outsider",
                Body = $"outside {i}",
                IsVerified = false,
                CreatedAt = DateTime.UnixEpoch.AddHours(1).AddMinutes(i)
            });
        context.IssueComments = verified.Concat(unverified).ToList();

        var result = await new WriteTriageContextStep(null).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var report = await File.ReadAllTextAsync(Path.Combine(_workspace, AgentWorkspacePaths.IssueContextFilePath));
        report.Should().Contain("inside 1").And.Contain("inside 2").And.Contain("inside 3");
        report.Should().Contain("outside 60").And.NotContain("outside 50\n");

        // The step records the issue context it wrote: 3 verified plus the 50 newest unverified comments.
        events.Should().ContainSingle(e => e.MessageTemplate.Text.Contains("issue context:"))
            .Which.RenderMessage().Should().Contain("50 unverified of 53 comments, author verified: True");
    }

    [Fact]
    public async Task WriteContext_ListsTheOpenIssuesOfEveryTracker_SkippingTheTriagedIssue_AndToleratesAFailingTracker()
    {
        var context = Context(project: new DecompositionProjectContext
        {
            ProjectName = "Shop",
            Repositories =
            [
                Repo("checkout-api", "rp-api", "t-api"),
                Repo("storefront-web", "rp-web", "t-web"),
                Repo("payments-worker", "rp-pay", "t-pay"),
            ],
        });
        context.Issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "431",
            Title = "Checkout returns 502",
            Description = "Since 14:05 one in five checkouts fails.",
            Labels = [],
            Url = "https://tracker/431",
        };
        _issueOps.Setup(o => o.ListOpenIssuesForProviderAsync("t-api", 1, It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(Summary("7", "Retry storm", "https://tracker/7"), Summary("431", "The report itself", "https://tracker/431")));
        _issueOps.Setup(o => o.ListOpenIssuesForProviderAsync("t-web", 1, It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("tracker down"));
        _issueOps.Setup(o => o.ListOpenIssuesForProviderAsync("t-pay", 1, It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(Summary("3", "Refund twice", null)));

        var result = await new WriteTriageContextStep(null).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        context.Run.OpenIssuesDownloaded.Should().Be(2);
        var files = Directory.GetFiles(Path.Combine(_workspace, AgentWorkspacePaths.OpenIssuesDirectory)).Select(Path.GetFileName);
        files.Should().BeEquivalentTo("checkout-api-7.md", "payments-worker-3.md");
        _issueOps.Verify(o => o.ListClosedIssuesForProviderAsync("t-web", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never, "a tracker that is down must not cost a second round of retries");
    }

    [Fact]
    public async Task WriteContext_TriageFromTheEpicTracker_AlsoListsItsOpenIssues()
    {
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));
        SetupListedIssue("t-epic",
            Summary("12", "Checkout 502 again", "https://epic/12"),
            Summary("431", "The report itself", "https://tracker/431"));

        var (result, context, files) = await RunTriageContextAsync("t-epic");

        result.Should().Be(StepResult.Continue);
        context.Run.OpenIssuesDownloaded.Should().Be(2);
        files.Should().BeEquivalentTo("checkout-api-7.md", "issue-tracker-12.md");
    }

    [Fact]
    public async Task WriteContext_OwnTrackerIsARepositoryTracker_IsListedOnce()
    {
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));

        var (result, _, files) = await RunTriageContextAsync("t-api");

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(o => o.ListOpenIssuesForProviderAsync("t-api", 1, It.IsAny<int>(), null, It.IsAny<CancellationToken>()), Times.Once);
        files.Should().NotContain(f => f.StartsWith("issue-tracker-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteContext_OperatorTriage_ListsNoOwnTracker()
    {
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));

        var (result, _, files) = await RunTriageContextAsync(TriageConstants.ProviderConfigId);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(o => o.ListOpenIssuesForProviderAsync("triage", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()), Times.Never);
        files.Should().NotContain(f => f.StartsWith("issue-tracker-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteContext_ListsTheRecentlyClosedIssuesOfEveryTracker_MarkedAsClosed()
    {
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));
        SetupListedIssue("t-epic", Summary("12", "Checkout 502 again", "https://epic/12"));
        SetupClosedIssues("t-api", Summary("5", "Retry storm in the worker", "https://tracker/5"));
        SetupClosedIssues("t-epic", Summary("9", "Checkout 502", "https://epic/9"));

        var (result, context, files) = await RunTriageContextAsync("t-epic");

        result.Should().Be(StepResult.Continue);
        files.Should().BeEquivalentTo("checkout-api-7.md", "checkout-api-5.md", "issue-tracker-12.md", "issue-tracker-9.md");
        (await ReadIssueFileAsync("checkout-api-5.md")).Should().Contain("status: closed").And.Contain("# Retry storm in the worker");
        (await ReadIssueFileAsync("issue-tracker-9.md")).Should().Contain("status: closed");
        (await ReadIssueFileAsync("checkout-api-7.md")).Should().NotContain("status:");
        (await ReadIssueFileAsync("issue-tracker-12.md")).Should().NotContain("status:");
        context.Run.OpenIssuesDownloaded.Should().Be(4, "the run page shows all downloaded issues, as for a decomposition");
        _callbacks.Verify(c => c.EmitOutputLine(It.Is<string>(line => line.Contains("2 open and 2 recently closed issues"))), Times.Once);
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 1, 1)]
    [InlineData(8, 6, 2)]
    [InlineData(50, 38, 12)]
    public async Task WriteContext_SplitsTheCapOfATracker_UpToAQuarterForClosedIssues(int cap, int expectedOpen, int expectedClosed)
    {
        // Short pages: a provider drops pull requests from a page, so one page rarely fills the budget
        const int perPage = 5;
        PagedResult<IssueSummary> PageOf(string prefix, int page) => new()
        {
            Items = Enumerable.Range((page - 1) * perPage, perPage).Select(i => Summary($"{prefix}{i}", "An issue", null)).ToList(),
            Page = page,
            PageSize = perPage,
            HasMore = true,
        };
        _issueOps.Setup(o => o.ListOpenIssuesForProviderAsync("t-api", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int page, int _, IReadOnlyList<string>? _, CancellationToken _) => PageOf("open", page));
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync("t-api", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int page, int _, IReadOnlyList<string>? _, DateTime? _, CancellationToken _) => PageOf("closed", page));

        var (_, context, files) = await RunTriageContextAsync("t-api", maxIssues: cap);

        files.Count(f => f.StartsWith("checkout-api-open", StringComparison.Ordinal)).Should().Be(expectedOpen);
        files.Count(f => f.StartsWith("checkout-api-closed", StringComparison.Ordinal)).Should().Be(expectedClosed);
        context.Run.OpenIssuesDownloaded.Should().Be(cap);
    }

    [Fact]
    public async Task WriteContext_AsksForClosedIssuesOfTheLast30Days()
    {
        var before = DateTime.UtcNow.AddDays(-30);
        DateTime? since = null;
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync("t-api", 1, It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, int _, int _, IReadOnlyList<string>? _, DateTime? value, CancellationToken _) => since = value)
            .ReturnsAsync(Page());

        await RunTriageContextAsync("t-api");

        since.Should().NotBeNull();
        since!.Value.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow.AddDays(-30));
    }

    [Fact]
    public async Task WriteContext_TheTriagedIssue_IsLeftOutInEitherState_AndTakesNoSlot()
    {
        SetupListedIssue("t-api", Summary("431", "The report itself", "https://tracker/431"), Summary("7", "Retry storm", "https://tracker/7"));
        SetupClosedIssues("t-api", Summary("431", "The report itself", "https://tracker/431"), Summary("5", "Refund twice", "https://tracker/5"));

        var (_, _, files) = await RunTriageContextAsync("t-api", maxIssues: 2);

        files.Should().BeEquivalentTo("checkout-api-7.md", "checkout-api-5.md");
    }

    [Fact]
    public async Task WriteContext_ClosedListingFails_KeepsTheTrackersOpenIssues()
    {
        var events = new List<Serilog.Events.LogEvent>();
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync("t-api", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("listing refused"));

        var (result, context, files) = await RunTriageContextAsync(
            "t-api", logger: new Serilog.LoggerConfiguration().WriteTo.Sink(new ListSink(events)).CreateLogger());

        result.Should().Be(StepResult.Continue);
        files.Should().BeEquivalentTo("checkout-api-7.md");
        context.Run.OpenIssuesDownloaded.Should().Be(1);
        events.Should().ContainSingle(e => e.Level == Serilog.Events.LogEventLevel.Warning && e.Exception is InvalidOperationException);
        _callbacks.Verify(c => c.EmitOutputLine(It.Is<string>(line => line.Contains("Could not list the closed issues of checkout-api"))), Times.Once);
    }

    [Fact]
    public async Task WriteContext_CancelledWhileListingClosedIssues_IsRethrown()
    {
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync("t-api", It.IsAny<int>(), It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        SetupListedIssue("t-api", Summary("7", "Retry storm", "https://tracker/7"));

        var act = () => RunTriageContextAsync("t-api");

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── TriageInvestigationStep ──────────────────────────────────────────────

    [Fact]
    public async Task Investigation_ValidResultWithoutReview_ContinuesAndNormalisesTheFile()
    {
        var context = Context(config: Config(review: false));
        AgentWrites(ValidResult);

        var result = await new TriageInvestigationStep(reportToTracker: false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        context.Run.Metrics.PhaseBreakdown.Should().ContainKey("triage");
        var normalised = JsonSerializer.Deserialize<TriageResult>(
            await File.ReadAllTextAsync(ResultPath), PipelineJsonOptions.Lenient)!;
        normalised.Drafts.Single().Id.Should().Be("d1");
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Investigating), Times.Once);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.ReviewingRca), Times.Never);
    }

    [Fact]
    public async Task Investigation_NamesTheRunsMcpServersInThePrompt()
    {
        var context = Context(config: Config(review: false));
        string? prompt = null;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) => prompt = request.Prompt)
            .ReturnsAsync(() =>
            {
                File.WriteAllText(ResultPath, ValidResult);
                return Ok();
            });

        await new TriageInvestigationStep(false, ["observability", "tracker"]).ExecuteAsync(context, CancellationToken.None);

        prompt.Should().Contain("MCP servers configured for this run: `observability`, `tracker`.");
    }

    [Fact]
    public async Task Investigation_McpSecret_IsMaskedInTheValidatedFile()
    {
        var context = Context(config: Config(review: false));
        var mcp = TriageSecretMasking.McpSecrets(
        [
            new McpServerConfig { Name = "grafana", Type = "http", Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer glsa_live-token" } },
        ]);
        AgentWrites(ValidResult.Replace("acks before", "acks (queried with glsa_live-token) before", StringComparison.Ordinal));

        var result = await new TriageInvestigationStep(false, null, mcp).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var written = await File.ReadAllTextAsync(ResultPath);
        written.Should().NotContain("glsa_live-token").And.Contain("***");
    }

    [Fact]
    public async Task Investigation_SecretAcrossTheSummaryCut_IsMaskedBeforeTheCut()
    {
        var context = Context(config: Config(review: false));
        var secret = "canary-secret-7f3a-canary-secret";
        context.InjectedSecrets = new Dictionary<string, string> { ["API_TOKEN"] = secret };
        AgentWrites(ValidResult.Replace(
            "The worker acks before it updates the order.",
            new string('x', 3_990) + secret,
            StringComparison.Ordinal));

        var result = await new TriageInvestigationStep(reportToTracker: false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var written = await File.ReadAllTextAsync(ResultPath);
        written.Should().NotContain("canary-sec").And.Contain("***");
    }

    [Fact]
    public async Task Investigation_NoResultFile_FailsTheRun()
    {
        var context = Context(config: Config(review: false));
        AgentWrites(null);

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Contain("did not produce a triage result");
    }

    [Fact]
    public async Task Investigation_ResultTooLarge_FailsTheRun()
    {
        var context = Context(config: Config(review: false));
        AgentWrites(ValidResult.Replace("\"summary\": \"", "\"summary\": \"" + new string('x', TriageConstants.MaxResultBytes), StringComparison.Ordinal));

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Contain("too large");
    }

    [Fact]
    public async Task Investigation_CauseFoundWithoutChecks_FailsValidation()
    {
        var context = Context(config: Config(review: false));
        AgentWrites("""{ "verdict": "cause_found", "summary": "s", "investigated": [] }""");

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Contain("lists nothing it investigated");
    }

    [Fact]
    public async Task Investigation_RefinementBreaksTheFile_KeepsTheFirstResult()
    {
        var context = Context(config: Config(review: true));
        var reviewPath = Path.Combine(_workspace, AgentWorkspacePaths.TriageReviewFilePath);
        var call = 0;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (call++)
                {
                    case 0: File.WriteAllText(ResultPath, ValidResult); break;                      // investigation
                    case 1: File.WriteAllText(reviewPath, "[CRITICAL] E1 has no source"); break;   // review
                    default: File.WriteAllText(ResultPath, "{ broken"); break;                     // refinement
                }
                return Ok();
            });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        call.Should().Be(3);
        TriageResultParser.Parse(await File.ReadAllTextAsync(ResultPath)).Result!.Verdict.Should().Be(TriageVerdict.CauseFound);
        context.Run.Metrics.PhaseBreakdown.Should().ContainKeys("triage", "triage_review", "triage_refinement");
    }

    [Fact]
    public async Task Investigation_ReviewAndRefinementCost_IsAddedToTheRun()
    {
        var context = Context(config: Config(review: true));
        var reviewPath = Path.Combine(_workspace, AgentWorkspacePaths.TriageReviewFilePath);
        var usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 };
        var call = 0;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (call++)
                {
                    case 0:                                                                          // investigation
                        File.WriteAllText(ResultPath, ValidResult);
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 1.00m };
                    case 1:                                                                          // review
                        File.WriteAllText(reviewPath, "[CRITICAL] E1 has no source");
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 0.25m };
                    default:                                                                         // refinement
                        File.WriteAllText(ResultPath, ValidResult);
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 0.10m };
                }
            });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        call.Should().Be(3);
        context.Run.TotalCost.Should().Be(1.35m,
            because: "the run cost is the investigation (1.00) plus the review (0.25) and the refinement (0.10)");
        context.Run.Metrics.PhaseBreakdown["triage_review"].Cost.Should().Be(0.25m);
        context.Run.Metrics.PhaseBreakdown["triage_refinement"].Cost.Should().Be(0.10m);
    }

    [Fact]
    public async Task Investigation_ReviewHitByProviderRateLimit_IsRetriedAndStillRefines()
    {
        var events = new List<Serilog.Events.LogEvent>();
        var context = Context(
            config: Config(review: true) with { TransientRetryDelay = TimeSpan.Zero },
            logger: new Serilog.LoggerConfiguration().WriteTo.Sink(new ListSink(events)).CreateLogger());
        var reviewPath = Path.Combine(_workspace, AgentWorkspacePaths.TriageReviewFilePath);
        var call = 0;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (call++)
                {
                    case 0: File.WriteAllText(ResultPath, ValidResult); return Ok();                  // investigation
                    case 1:
                        return new AgentResult                                                    // review, rate-limited
                        {
                            ExitCode = 1,
                            OutputLines = [],
                            ErrorCategory = AgentErrorCategory.ProviderRateLimit
                        };
                    case 2: File.WriteAllText(reviewPath, "[CRITICAL] E1 has no source"); return Ok(); // review, sent again
                    default: File.WriteAllText(ResultPath, ValidResult); return Ok();                 // refinement
                }
            });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        call.Should().Be(4, "the rate-limited review is sent again, and its findings still trigger the refinement");
        context.Run.Metrics.PhaseBreakdown["triage_review"].SessionCount.Should().Be(2);
        context.Run.Metrics.PhaseBreakdown["triage_refinement"].SessionCount.Should().Be(1);
        events.Should().Contain(
            e => e.RenderMessage().Contains("Triage review agent", StringComparison.Ordinal),
            "the review call is monitored under the triage review label");
    }

    [Fact]
    public async Task Investigation_ReviewThrows_FailsTheRun()
    {
        var context = Context(config: Config(review: true));
        var call = 0;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((_, _, _) =>
            {
                if (call++ == 0)
                {
                    File.WriteAllText(ResultPath, ValidResult);
                    return Task.FromResult(Ok());
                }
                throw new InvalidOperationException("the review agent crashed");
            });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Be("Adversarial review failed to execute");
        _callbacks.Verify(c => c.EmitOutputLine("❌ The review of the root cause analysis failed to execute"), Times.Once);
    }

    [Fact]
    public async Task Investigation_ReviewWithoutRefinement_DoesNotReReadTheResultFile()
    {
        var context = Context(config: Config(review: true));
        var reviewPath = Path.Combine(_workspace, AgentWorkspacePaths.TriageReviewFilePath);
        var refinedResult = ValidResult.Replace(
            "The worker acks before it updates the order.", "This refined summary must not be read.", StringComparison.Ordinal);
        var call = 0;
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (call++)
                {
                    case 0: // investigation
                        File.WriteAllText(ResultPath, ValidResult);
                        break;
                    case 1: // review finds only a suggestion, so no refinement runs
                        File.WriteAllText(reviewPath, "[SUGGESTION] Name the consumer group.");
                        File.WriteAllText(ResultPath, refinedResult);
                        break;
                }
                return Ok();
            });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        call.Should().Be(2, "a review that finds no critical or warning issue must not dispatch a refinement");
        var final = TriageResultParser.Parse(await File.ReadAllTextAsync(ResultPath)).Result!;
        final.Summary.Should().Be("The worker acks before it updates the order.",
            "without a refinement the reviewed result stays current, even if the file changed after the review");
    }

    [Fact]
    public async Task Investigation_AgentExitsNonZero_FailsTheRun()
    {
        var context = Context(config: Config(review: false));
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 2, OutputLines = [] });

        var result = await new TriageInvestigationStep(false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureCategory.Should().Be(FailureReason.ExitCodeFailure);
    }

    // ── ReportTriageResultStep ───────────────────────────────────────────────

    [Fact]
    public async Task Report_OperatorTriage_ReportsToTheApiOnly()
    {
        var context = Context();
        await File.WriteAllTextAsync(ResultPath, ValidResult);

        var result = await new ReportTriageResultStep(reportToTracker: false).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(o => o.ReportTriageResultAsync(It.Is<string>(j => j.Contains("cause_found")), It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        context.Run.FinalLabel.Should().BeNull();
    }

    [Fact]
    public async Task Report_TrackerTriage_PostsTheMaskedComment_AndSetsTheReviewLabel()
    {
        var context = Context();
        context.InjectedSecrets = new Dictionary<string, string> { ["DB_PASSWORD"] = "hunter2-secret" };
        await File.WriteAllTextAsync(ResultPath, ValidResult.Replace("acks before", "acks (hunter2-secret) before", StringComparison.Ordinal));
        string? posted = null;
        _issueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => posted = body)
            .ReturnsAsync("c1");
        _issueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var result = await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        posted.Should().StartWith(TriageConstants.CommentMarker).And.NotContain("hunter2-secret").And.Contain("***");
        _issueOps.Verify(o => o.SwapLabelAsync(context.Run.IssueIdentifier, AgentLabels.TriageReview, It.IsAny<CancellationToken>()), Times.Once);
        context.Run.FinalLabel.Should().Be(AgentLabels.TriageReview);
    }

    [Fact]
    public async Task Report_McpCredentials_AreMaskedInTheReportedResultAndTheComment()
    {
        var context = Context();
        var mcp = TriageSecretMasking.McpSecrets(
        [
            new McpServerConfig { Name = "grafana", Type = "http", Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer glsa_live-token" } },
        ]);
        await File.WriteAllTextAsync(ResultPath, ValidResult.Replace("acks before", "acks (queried with glsa_live-token) before", StringComparison.Ordinal));
        string? reported = null;
        string? posted = null;
        _issueOps.Setup(o => o.ReportTriageResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((json, _) => reported = json)
            .Returns(Task.CompletedTask);
        _issueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => posted = body)
            .ReturnsAsync("c1");
        _issueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await new ReportTriageResultStep(reportToTracker: true, mcp).ExecuteAsync(context, CancellationToken.None);

        reported.Should().NotContain("glsa_live-token").And.Contain("queried with ***");
        posted.Should().NotContain("glsa_live-token");
    }

    [Fact]
    public async Task Report_SecretWithMarkdownCharacters_IsMaskedBeforeTheCommentIsSanitized()
    {
        // Sanitizing escapes characters such as | and @: masking afterwards would no longer find the value
        var context = Context();
        context.InjectedSecrets = new Dictionary<string, string> { ["API_KEY"] = "zq9|xv7@kk" };
        await File.WriteAllTextAsync(ResultPath, ValidResult.Replace("acks before", "acks (key zq9|xv7@kk) before", StringComparison.Ordinal));
        string? posted = null;
        _issueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => posted = body)
            .ReturnsAsync("c1");
        _issueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);

        posted.Should().NotContain("zq9").And.NotContain("xv7").And.Contain("key ***");
    }

    [Fact]
    public async Task Report_TrackerTriage_UpdatesTheExistingRcaComment()
    {
        var context = Context();
        await File.WriteAllTextAsync(ResultPath, ValidResult);
        _issueOps.Setup(o => o.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>
            {
                new() { Id = "41", Author = "bot", Body = TriageConstants.CommentMarker + "\nold", CreatedAt = DateTime.UnixEpoch },
                new() { Id = "42", Author = "anna", Body = "please look at the worker", CreatedAt = DateTime.UnixEpoch },
            });
        _issueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _issueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);

        _issueOps.Verify(o => o.UpdateCommentAsync(context.Run.IssueIdentifier, 41, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReportTriageResult_UnverifiedRcaComment_PostsNewComment()
    {
        var context = await ReportWithExistingRcaCommentAsync(isVerified: false);

        _issueOps.Verify(o => o.PostCommentAsync(
            context.Run.IssueIdentifier,
            It.Is<string>(body => body.Contains(TriageConstants.CommentMarker)),
            It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReportTriageResult_VerifiedRcaComment_Updates()
    {
        var context = await ReportWithExistingRcaCommentAsync(isVerified: true);

        _issueOps.Verify(o => o.UpdateCommentAsync(context.Run.IssueIdentifier, 41, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Report_ApiRefusesTheResult_FailsBeforeAnythingIsPosted()
    {
        var context = Context();
        await File.WriteAllTextAsync(ResultPath, ValidResult);
        _issueOps.Setup(o => o.ReportTriageResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("hub down"));

        var result = await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        _issueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        context.Run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    [Fact]
    public async Task Report_CommentFails_FailsTheRun()
    {
        var context = Context();
        await File.WriteAllTextAsync(ResultPath, ValidResult);
        _issueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("rate limited"));

        var result = await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private string ResultPath => Path.Combine(_workspace, AgentWorkspacePaths.TriageResultFilePath);

    /// <summary>
    /// Reports a valid triage result to the tracker when the issue already has one comment carrying the
    /// root cause analysis marker, whose author is verified or not.
    /// </summary>
    private async Task<PipelineStepContext> ReportWithExistingRcaCommentAsync(bool? isVerified)
    {
        var context = Context();
        await File.WriteAllTextAsync(ResultPath, ValidResult);
        _issueOps.Setup(o => o.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>
            {
                new() { Id = "41", Author = "someone", Body = TriageConstants.CommentMarker + "\nold", CreatedAt = DateTime.UnixEpoch, IsVerified = isVerified },
            });
        _issueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _issueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("c1");
        _issueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await new ReportTriageResultStep(reportToTracker: true).ExecuteAsync(context, CancellationToken.None);
        return context;
    }

    private void AgentWrites(string? json) =>
        _agent.Setup(p => p.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                if (json is not null)
                    File.WriteAllText(ResultPath, json);
                return Ok();
            });

    private static AgentResult Ok() => new()
    {
        ExitCode = 0,
        OutputLines = [],
        Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 },
    };

    private static PipelineConfiguration Config(bool review) => new()
    {
        WorkspaceBaseDirectory = Path.GetTempPath(),
        AgentTimeout = TimeSpan.FromMinutes(30),
        StallPollInterval = TimeSpan.FromSeconds(30),
        StallWarningInterval = TimeSpan.FromMinutes(2),
        TriageReviewEnabled = review,
        MaxOpenIssuesForContext = 50,
    };

    private PipelineStepContext Context(
        PipelineConfiguration? config = null, DecompositionProjectContext? project = null, ILogger? logger = null)
    {
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "431",
            IssueTitle = "Checkout returns 502",
            IssueProviderConfigId = "",
            RepoProviderConfigId = "rp-api",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Triage,
            ProjectId = "p1",
            ProjectName = "Shop",
            WorkspacePath = _workspace,
        };
        return new PipelineStepContext
        {
            Run = run,
            Config = config ?? Config(review: false),
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = _agent.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = _issueOps.Object,
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(Logger),
            Logger = logger ?? Logger,
            ProjectContext = project,
            Issue = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "431",
                Title = "Checkout returns 502",
                Description = "Since 14:05 one in five checkouts fails.",
                Labels = [],
            },
        };
    }

    private void SetupListedIssue(string trackerId, params IssueSummary[] issues) =>
        _issueOps.Setup(o => o.ListOpenIssuesForProviderAsync(trackerId, 1, It.IsAny<int>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(issues));

    private void SetupClosedIssues(string trackerId, params IssueSummary[] issues) =>
        _issueOps.Setup(o => o.ListClosedIssuesForProviderAsync(trackerId, 1, It.IsAny<int>(), null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Page(issues));

    private Task<string> ReadIssueFileAsync(string name) =>
        File.ReadAllTextAsync(Path.Combine(_workspace, AgentWorkspacePaths.OpenIssuesDirectory, name));

    private async Task<(StepResult Result, PipelineStepContext Context, string[] Files)> RunTriageContextAsync(
        string? ownTrackerId, int maxIssues = 50, ILogger? logger = null)
    {
        var context = Context(
            config: Config(review: false) with { MaxOpenIssuesForContext = maxIssues },
            project: new DecompositionProjectContext
            {
                ProjectName = "Shop",
                Repositories = [Repo("checkout-api", "rp-api", "t-api")],
            },
            logger: logger);
        context.Issue = new IssueDetail
        {
            Identifier = "431",
            Title = "Checkout returns 502",
            Description = "Since 14:05 one in five checkouts fails.",
            Labels = [],
            IsAuthorVerified = true,
            Url = "https://tracker/431",
        };

        var result = await new WriteTriageContextStep(null, ownTrackerId).ExecuteAsync(context, CancellationToken.None);
        var files = Directory.GetFiles(Path.Combine(_workspace, AgentWorkspacePaths.OpenIssuesDirectory))
            .Select(Path.GetFileName)
            .Select(name => name!)
            .ToArray();
        return (result, context, files);
    }

    private static RepositoryTarget Repo(string name, string repoId, string trackerId) => new()
    {
        TemplateName = name,
        Description = "",
        RepoProviderId = repoId,
        IssueProviderId = trackerId,
    };

    private static IssueSummary Summary(string id, string title, string? url) => new()
    {
        Identifier = id,
        Title = title,
        Labels = [],
        Url = url,
    };

    private static PagedResult<IssueSummary> Page(params IssueSummary[] items) => new()
    {
        Items = items,
        Page = 1,
        PageSize = 50,
        HasMore = false,
    };

    private sealed class ListSink(List<Serilog.Events.LogEvent> events) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => events.Add(logEvent);
    }
}
