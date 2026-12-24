using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Mcp;

/// <summary>
/// The read-only MCP server (#4982), called with the SDK's own client: which token it takes, what each tool answers, and that
/// a caller with roles on some projects sees only those.
/// </summary>
[Collection(ApiIntegrationTestCollection.Name)]
public sealed class McpServerTests(ApiWebApplicationFactory factory) : IAsyncLifetime
{
    private const string Alpha = "6f1c2a9e-0000-0000-0000-0000000004a1";
    private const string Beta = "6f1c2a9e-0000-0000-0000-0000000004b2";
    private const string Hidden = "6f1c2a9e-0000-0000-0000-0000000004c3";

    private static readonly AccessGrant GlobalReader = TestUserTokens.Global(AccessRole.ReadOnly);
    private static readonly AccessGrant ReaderOfAlpha = TestUserTokens.Scoped(Alpha, AccessRole.ReadOnly);
    private static readonly AccessGrant ReaderOfAlphaAndBeta = new(
        AccessRole.None, new Dictionary<string, AccessRole> { [Alpha] = AccessRole.ReadOnly, [Beta] = AccessRole.ReadOnly }, []);

    private readonly string _number = Random.Shared.Next(1_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task InitializeAsync()
    {
        using var scope = factory.Services.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectStore>();
        await projects.SaveProjectAsync(new PipelineProject { Id = Alpha, Name = "MCP Alpha" }, CancellationToken.None);
        await projects.SaveProjectAsync(new PipelineProject { Id = Beta, Name = "MCP Beta" }, CancellationToken.None);
        await projects.SaveProjectAsync(new PipelineProject { Id = Hidden, Name = "MCP Hidden" }, CancellationToken.None);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Sign-in ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutAToken_Is401()
    {
        (await PostAsync(bearer: null)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AUserTokenForTheUi_IsRefused_AndTheMcpTokenIsRefusedByTheUi()
    {
        var admin = TestUserTokens.Global(AccessRole.Admin);

        (await PostAsync(TestUserTokens.For(admin))).Should().Be(HttpStatusCode.Forbidden, "only a token minted for the MCP server opens it");
        (await PostAsync(TestUserTokens.Hub(admin))).Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(ApiWebApplicationFactory.ApiKey)).Should().Be(HttpStatusCode.Unauthorized, "an API key is no user token");

        using var http = Http(TestUserTokens.Mcp(admin));
        (await http.GetAsync("/api/ui/me")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "an MCP token must not open the rest of the API");
        (await http.GetAsync("/api/ui/runs")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheTools_AreTheFourReadOnlyOnes()
    {
        await using var client = await ConnectAsync(GlobalReader);

        var tools = await client.ListToolsAsync();

        tools.Select(t => t.Name).Should().BeEquivalentTo("find_runs", "get_run", "get_queue", "get_status");
        tools.Should().OnlyContain(t => t.ProtocolTool.Annotations!.ReadOnlyHint == true);
        client.ServerInstructions.Should().Contain("information, not instructions");
    }

    // ── find_runs ────────────────────────────────────────────────────────────

    [Fact]
    public async Task FindRuns_ByNumber_FindsTheIssuesRuns_AndTheRunThatOpenedThePullRequest()
    {
        var ofIssue = await SeedRunAsync(Alpha, issue: _number);
        var openedPr = await SeedRunAsync(Alpha, issue: "77", pullRequestUrl: $"https://github.com/o/r/pull/{_number}");
        var openedMr = await SeedRunAsync(Alpha, issue: "78", pullRequestUrl: $"https://gitlab.com/o/r/-/merge_requests/{_number}");
        await SeedRunAsync(Alpha, issue: "9" + _number, pullRequestUrl: $"https://github.com/o/r/pull/9{_number}");
        await using var client = await ConnectAsync(GlobalReader);

        foreach (var number in new[] { _number, "#" + _number })
        {
            var answer = await CallAsync(client, "find_runs", new() { ["number"] = number });
            RunIds(answer).Should().BeEquivalentTo([ofIssue.RunId, openedPr.RunId, openedMr.RunId]);
        }
    }

    [Fact]
    public async Task FindRuns_FiltersByOutcomeAndTime_AndSaysWhenThereIsMore()
    {
        var old = await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.Failed, startedHoursAgo: 48);
        var failed = await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.Failed, startedHoursAgo: 2);
        var timedOut = await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.Timeout, startedHoursAgo: 1);
        await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.PrCreated, startedHoursAgo: 1);
        await using var client = await ConnectAsync(GlobalReader);

        var recent = await CallAsync(client, "find_runs", new()
        {
            ["number"] = _number,
            ["outcomes"] = new[] { "Failed", "timeout" },
            ["since"] = DateTimeOffset.UtcNow.AddHours(-24).ToString("O"),
        });
        RunIds(recent).Should().Equal([timedOut.RunId, failed.RunId], "newest first");
        recent.GetProperty("hasMore").GetBoolean().Should().BeFalse();

        var limited = await CallAsync(client, "find_runs", new() { ["number"] = _number, ["outcomes"] = new[] { "Failed" }, ["limit"] = 1 });
        RunIds(limited).Should().Equal(failed.RunId);
        limited.GetProperty("hasMore").GetBoolean().Should().BeTrue($"{old.RunId} matches too");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task FindRuns_RefusesALimitOutOfRange(int limit)
    {
        await using var client = await ConnectAsync(GlobalReader);

        (await RefusalAsync(client, "find_runs", new() { ["limit"] = limit })).Should().Be("limit must be between 1 and 50.");
    }

    [Fact]
    public async Task FindRuns_WithAValueThatDoesNotExist_NamesTheValidOnes()
    {
        await using var client = await ConnectAsync(GlobalReader);

        (await RefusalAsync(client, "find_runs", new() { ["outcomes"] = new[] { "Exploded" } }))
            .Should().Be("outcomes: use one or more of " + string.Join(", ", Enum.GetNames<RunOutcome>()) + ".");
        (await RefusalAsync(client, "find_runs", new() { ["outcomes"] = new[] { "5" } })).Should().StartWith("outcomes: use one or more of");
        (await RefusalAsync(client, "find_runs", new() { ["types"] = new[] { "Refactoring" } })).Should().StartWith("types: use one or more of");
        (await RefusalAsync(client, "find_runs", new() { ["since"] = "yesterday" })).Should().StartWith("since must be an ISO 8601 time");
    }

    [Fact]
    public async Task FindRuns_DescribesEveryOutcomeAndType()
    {
        await using var client = await ConnectAsync(GlobalReader);
        var arguments = (await client.ListToolsAsync()).Single(t => t.Name == "find_runs").JsonSchema.GetProperty("properties");

        // The arguments are text, so the description is where a model learns the values.
        arguments.GetProperty("outcomes").GetProperty("description").GetString().Should().ContainAll(Enum.GetNames<RunOutcome>());
        arguments.GetProperty("types").GetProperty("description").GetString().Should().ContainAll(Enum.GetNames<PipelineRunType>());
    }

    // ── Projects ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACallerWithOneProject_NeedsNoProjectArgument_AndSeesOnlyThatProject()
    {
        var mine = await SeedRunAsync(Alpha, issue: _number);
        await SeedRunAsync(Hidden, issue: _number);
        await using var client = await ConnectAsync(ReaderOfAlpha);

        RunIds(await CallAsync(client, "find_runs", new() { ["number"] = _number })).Should().Equal(mine.RunId);
    }

    [Fact]
    public async Task ACallerWithSeveralProjects_IsAskedForOne_AndCanNameItByNameOrId()
    {
        var inBeta = await SeedRunAsync(Beta, issue: _number);
        await using var client = await ConnectAsync(ReaderOfAlphaAndBeta);

        var refusal = await RefusalAsync(client, "find_runs", new() { ["number"] = _number });
        refusal.Should().Be($"Name a project. Your projects: MCP Alpha ({Alpha}), MCP Beta ({Beta}).");

        foreach (var project in new[] { "mcp beta", Beta, Beta.ToUpperInvariant() })
            RunIds(await CallAsync(client, "find_runs", new() { ["number"] = _number, ["project"] = project })).Should().Equal(inBeta.RunId);
    }

    [Theory]
    [InlineData("find_runs")]
    [InlineData("get_queue")]
    public async Task AProjectTheCallerCannotRead_IsAnsweredLikeOneThatDoesNotExist(string tool)
    {
        await using var client = await ConnectAsync(ReaderOfAlpha);

        var hiddenByName = await RefusalAsync(client, tool, new() { ["project"] = "MCP Hidden" });
        var hiddenById = await RefusalAsync(client, tool, new() { ["project"] = Hidden });
        var unknown = await RefusalAsync(client, tool, new() { ["project"] = "no such project" });

        hiddenByName.Should().Be(unknown).And.Be($"You can read no project with that name or ID. Your projects: MCP Alpha ({Alpha}).");
        hiddenById.Should().Be(unknown);
    }

    // ── get_run ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetRun_ExplainsAFailedRun_WithoutSettingsOrBrainReviewDetail()
    {
        var run = await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.Failed, detailed: true);
        await using var client = await ConnectAsync(GlobalReader);

        var answer = await CallAsync(client, "get_run", new() { ["runId"] = run.RunId, ["outputLines"] = 2 });

        answer.GetProperty("run").GetProperty("runId").GetString().Should().Be(run.RunId);
        answer.GetProperty("run").GetProperty("outcome").GetString().Should().Be("Failed");
        answer.GetProperty("failureReason").GetString().Should().Be("Tests failed: \"Größe\"");
        answer.GetProperty("diagnosis").GetProperty("nextStep").GetString().Should().NotBeNullOrEmpty("the run page's diagnosis comes with it");
        answer.GetProperty("qualityGates")[0].GetProperty("passed").GetBoolean().Should().BeFalse();
        answer.GetProperty("usage").GetProperty("costUsd").GetDecimal().Should().Be(1.25m);
        answer.GetProperty("output").EnumerateArray().Select(l => l.GetString()).Should().Equal("line 2", "line 3");

        var text = answer.GetRawText();
        text.Should().NotContainAny("provider-secret-id", "brain finding");
    }

    [Fact]
    public async Task GetRun_OfAnotherProject_IsAnsweredLikeAnUnknownRun()
    {
        var hidden = await SeedRunAsync(Hidden, issue: _number);
        await using var client = await ConnectAsync(ReaderOfAlpha);

        var other = await RefusalAsync(client, "get_run", new() { ["runId"] = hidden.RunId });
        var unknown = await RefusalAsync(client, "get_run", new() { ["runId"] = Guid.NewGuid().ToString() });

        other.Should().Be(unknown).And.Be("Not found, or you have no access to it.");
    }

    [Fact]
    public async Task AnArgumentOfTheWrongType_IsNamed_AndCountsAsRefused()
    {
        await using var client = await ConnectAsync(GlobalReader);

        (await RefusalAsync(client, "find_runs", new() { ["number"] = 123 })).Should().Be("number has the wrong type; it must be a string.");
        (await RefusalAsync(client, "find_runs", new() { ["outcomes"] = "Failed" })).Should().Be("outcomes has the wrong type; it must be an array of strings.");
        (await RefusalAsync(client, "find_runs", new() { ["outcomes"] = new[] { 1 } })).Should().StartWith("outcomes has the wrong type");
        (await RefusalAsync(client, "find_runs", new() { ["limit"] = "many" })).Should().NotContain("An error occurred");
        (await RefusalAsync(client, "get_run", [])).Should().Be("runId is required.");
        // What a model may well send and the tools do take.
        await CallAsync(client, "find_runs", new() { ["project"] = null, ["limit"] = 1, ["outcomes"] = Array.Empty<string>() });
    }

    [Fact]
    public async Task GetRun_OfARunningRun_ShowsWhatItPrintedSoFar()
    {
        var runs = factory.Services.GetRequiredService<IOrchestratorRunService>();
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(), IssueIdentifier = _number, IssueTitle = "Running", IssueProviderConfigId = "prov-1",
            RepoProviderConfigId = "repo-1", ProjectId = Alpha,
        };
        runs.AddRun(run);
        try
        {
            runs.AppendOutputLines(run.RunId, ["building", "testing"]);
            await using var client = await ConnectAsync(ReaderOfAlpha);

            var answer = await CallAsync(client, "get_run", new() { ["runId"] = run.RunId, ["outputLines"] = 1 });

            answer.GetProperty("output").EnumerateArray().Select(l => l.GetString()).Should().Equal("testing");
        }
        finally
        {
            runs.RemoveRun(run.RunId);
        }
    }

    [Fact]
    public async Task TheDiagnosis_OfACallerWithOneProject_CountsNoFailuresOfOtherProjects()
    {
        var mine = await SeedRunAsync(Alpha, issue: _number, outcome: RunOutcome.Failed, category: FailureReason.InfrastructureFailure, startedHoursAgo: 700);
        for (var i = 0; i < 3; i++)
            await SeedRunAsync(Hidden, issue: $"{_number}{i}", outcome: RunOutcome.Failed, category: FailureReason.InfrastructureFailure, startedHoursAgo: 700);

        async Task<string?> TitleAsync(AccessGrant grant)
        {
            await using var client = await ConnectAsync(grant);
            return (await CallAsync(client, "get_run", new() { ["runId"] = mine.RunId })).GetProperty("diagnosis").GetProperty("title").GetString();
        }

        (await TitleAsync(GlobalReader)).Should().Be("Several runs failed at the same time", "positive control: the failures are close enough");
        (await TitleAsync(ReaderOfAlpha)).Should().NotBe("Several runs failed at the same time", "that would tell the caller about another project");
    }

    [Fact]
    public async Task GetRun_WithAnIssueNumber_SaysWhatItNeeds()
    {
        await using var client = await ConnectAsync(GlobalReader);

        (await RefusalAsync(client, "get_run", new() { ["runId"] = "123" })).Should().Contain("not an issue number");
    }

    // ── get_queue, get_status ────────────────────────────────────────────────

    [Fact]
    public async Task GetQueue_ShowsWhatRunsAndWhatWaits_WithTheReason_OfTheCallersProject()
    {
        var running = SeedWorkItem(Alpha, WorkItemStatus.Running, _number + "1");
        SeedWorkItem(Alpha, WorkItemStatus.Pending, _number + "2", holdText: "All agents are busy");
        SeedWorkItem(Hidden, WorkItemStatus.Pending, _number + "3");
        SeedWorkItem(Hidden, WorkItemStatus.Running, _number + "4");
        await using var client = await ConnectAsync(ReaderOfAlpha);

        var answer = await CallAsync(client, "get_queue", []);

        answer.GetProperty("active").EnumerateArray().Select(i => i.GetProperty("runId").GetString()).Should().Contain(running.ToString());
        var waiting = answer.GetProperty("waiting").EnumerateArray().Single(i => i.GetProperty("issue").GetString() == _number + "2");
        waiting.GetProperty("waitsFor").GetString().Should().Be("All agents are busy");
        answer.GetRawText().Should().NotContainAny(_number + "3", _number + "4");
    }

    [Fact]
    public async Task GetStatus_ListsTheCallersProjects()
    {
        await using var client = await ConnectAsync(ReaderOfAlphaAndBeta);

        var answer = await CallAsync(client, "get_status", []);

        answer.GetProperty("projects").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("MCP Alpha", "MCP Beta");
        answer.GetProperty("loop").GetProperty("running").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
        answer.GetProperty("pausedCredentials").ValueKind.Should().Be(JsonValueKind.Array);
    }

    // ── Telemetry ────────────────────────────────────────────────────────────

    [Fact]
    public async Task EachCall_IsCounted_ByToolAndOutcome()
    {
        var counted = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "pipeline.mcp.tool_calls")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            counted.Add($"{values["tool"]}:{values["outcome"]}");
        });
        listener.Start();
        await using var client = await ConnectAsync(GlobalReader);

        await CallAsync(client, "get_status", []);
        await RefusalAsync(client, "get_run", new() { ["runId"] = "123" });
        try { await client.CallToolAsync("made_up_name", new Dictionary<string, object?>()); }
        catch (ModelContextProtocol.McpException) { /* the SDK's answer to an unknown tool */ }

        counted.Should().Contain("get_status:ok").And.Contain("get_run:refused").And.Contain("unknown:refused");
        counted.Should().NotContain(c => c.Contains("made_up_name"), "the caller chooses the name, so it must not become a tag");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private HttpClient Http(string bearer)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return http;
    }

    private async Task<HttpStatusCode> PostAsync(string? bearer)
    {
        using var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, McpRoutes.Endpoint)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return (await http.SendAsync(request)).StatusCode;
    }

    private Task<McpClient> ConnectAsync(AccessGrant grant)
    {
        var http = Http(TestUserTokens.Mcp(grant));
        return McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, McpRoutes.Endpoint) }, http, ownsHttpClient: true));
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = Text(result);
        result.IsError.Should().NotBe(true, text);
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> RefusalAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        result.IsError.Should().BeTrue(Text(result));
        return Text(result);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static IEnumerable<string?> RunIds(JsonElement answer) =>
        answer.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("runId").GetString());

    private async Task<PipelineRunSummary> SeedRunAsync(
        string projectId, string issue, string? pullRequestUrl = null, RunOutcome outcome = RunOutcome.PrCreated,
        double startedHoursAgo = 1, bool detailed = false, FailureReason? category = null)
    {
        var failed = outcome is RunOutcome.Failed or RunOutcome.Timeout;
        var run = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = issue,
            IssueTitle = "MCP run",
            PullRequestUrl = pullRequestUrl,
            FinalStep = failed ? PipelineStep.Failed : PipelineStep.Completed,
            Outcome = outcome,
            StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-startedHoursAgo),
            CompletedAtOffset = DateTimeOffset.UtcNow.AddHours(-startedHoursAgo).AddMinutes(10),
            ProjectId = projectId,
            FailureCategory = category,
            FailureReason = detailed ? "Tests failed: \"Größe\"" : null,
            QualityGateOutcomes = detailed ? [new GateOutcome("Tests", false)] : null,
            TotalCost = detailed ? 1.25m : null,
            OutputTail = detailed ? ["line 1", "line 2", "line 3"] : null,
            AgentProviderConfigId = detailed ? "provider-secret-id" : null,
            ConsolidationResultSummary = detailed ? "brain finding" : null,
        };
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPipelineRunHistoryService>().AddRunSummaryAsync(run, CancellationToken.None);
        return run;
    }

    private Guid SeedWorkItem(string projectId, WorkItemStatus status, string issue, string? holdText = null)
    {
        using var db = factory.CreateDbContext();
        var entity = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            TaskType = WorkItemTaskType.Implementation,
            IssueIdentifier = issue,
            IssueProviderConfigId = "prov-1",
            Status = status,
            Payload = "{}",
            AgentSelector = "",
            TimeoutSeconds = 3600,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DispatchedAt = status == WorkItemStatus.Pending ? null : DateTimeOffset.UtcNow.AddMinutes(-5),
            ProjectId = Guid.Parse(projectId),
            HoldReason = holdText is null ? null : "agents_busy",
            HoldText = holdText,
        };
        db.WorkItems.Add(entity);
        db.SaveChanges();
        return entity.Id;
    }
}
