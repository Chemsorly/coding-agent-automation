using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Tests for the MCP tool-call counting feature: <see cref="OpenCodeAgentProvider.ToolKey"/>,
/// event tool-call tracking in <see cref="SseCallState"/>, and end-to-end
/// <see cref="AgentResult.ToolCalls"/> / <see cref="AgentResult.UnavailableMcpServers"/> population.
/// </summary>
public class OpenCodeMcpToolCallTests
{
    // ── ToolKey unit tests ───────────────────────────────────────────────

    [Theory]
    [InlineData("sonarqube_get_issues", new[] { "sonarqube" }, "sonarqube/get_issues")]
    [InlineData("context_7_resolve_library_id", new[] { "context 7" }, "context 7/resolve_library_id")]
    [InlineData("grafana_query_loki_logs", new[] { "grafana", "grafana_cloud" }, "grafana/query_loki_logs")]
    [InlineData("grafana_cloud_list", new[] { "grafana", "grafana_cloud" }, "grafana_cloud/list")]
    [InlineData("shell", new[] { "sonarqube" }, null)]
    [InlineData("edit", new[] { "sonarqube" }, null)]
    [InlineData("read", new[] { "sonarqube" }, null)]
    [InlineData("execute", new[] { "sonarqube" }, null)]
    [InlineData("webfetch", new[] { "sonarqube" }, "web/fetch")]
    [InlineData("websearch", new[] { "sonarqube" }, "web/search")]
    [InlineData("sonarqube_", new[] { "sonarqube" }, null)]
    // Code Mode's nested calls, as OpenCode 2.5.1 lists them in execute's metadata
    [InlineData("my_echo.echo_text", new[] { "my.echo" }, "my.echo/echo_text")]
    [InlineData("tools.context_7.resolve_library_id", new[] { "context 7" }, "context 7/resolve_library_id")]
    [InlineData("grafana_cloud.list", new[] { "grafana", "grafana_cloud" }, "grafana_cloud/list")]
    [InlineData("my_server.run", new[] { "my-server" }, "my-server/run")]
    public void ToolKey_ReturnsExpectedKey(string tool, string[] serverNames, string? expected)
    {
        OpenCodeAgentProvider.ToolKey(tool, serverNames).Should().Be(expected);
    }

    // ── Event tracking ───────────────────────────────────────────────────

    private static (FakeContext Ctx, OpenCodeCaptureSink Sink) CreateContextWithCaptureSink(
        FakeRun run, IReadOnlyDictionary<string, string>? mcpSecrets = null)
    {
        var sink = new OpenCodeCaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(sink).CreateLogger();
        var server = new FakeOpenCodeServer();
        server.EnqueueRun(run);
        var provider = new OpenCodeAgentProvider(server, logger)
        {
            SseDrainWindow = TimeSpan.FromMilliseconds(100),
            SettlePollInterval = TimeSpan.FromMilliseconds(40),
            McpConfigPathOverride = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".json"),
            McpSecrets = mcpSecrets ?? new Dictionary<string, string>(),
        };
        return (new FakeContext(server, new Moq.Mock<ILogger>(), provider), sink);
    }

    [Fact]
    public async Task ToolCall_SuccessAfterCall_CountedOnce_NullOnOutputLine()
    {
        var (ctx, _) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => [.. FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { }), FakeEvents.ToolSucceeded(s, "c1")]
        });
        ctx.Server.McpServers = [("sonarqube", "connected")];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.ToolCalls.Should().ContainSingle().Which.Value.Calls.Should().Be(1);
        result.ToolCalls!["sonarqube/get_issues"].FailedAuth.Should().Be(0);
    }

    [Fact]
    public async Task ToolCallThatNeverRan_IsNotCounted()
    {
        var (ctx, _) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => [FakeEvents.ToolStarted(s, "c1", "sonarqube_get_issues")] // input streamed, then interrupted
        });
        ctx.Server.McpServers = [("sonarqube", "connected")];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.ToolCalls.Should().BeNull();
    }

    [Fact]
    public async Task McpStatus_MapsFailedAndNeedsAuth_ToUnavailableServers()
    {
        var (ctx, sink) = CreateContextWithCaptureSink(new FakeRun());
        ctx.Server.McpServers =
        [
            ("sonarqube", "connected"), ("grafana", "failed"), ("github", "needs_auth"),
            ("gitlab", "needs_client_registration"), ("old", "disabled"), ("slow", "pending")
        ];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.UnavailableMcpServers.Should().NotBeNull();
        result.UnavailableMcpServers!.Should().HaveCount(3);
        result.UnavailableMcpServers.Should().ContainKey("grafana").WhoseValue.Should().Be("failed");
        result.UnavailableMcpServers.Should().ContainKey("github").WhoseValue.Should().Be("needs-auth");
        result.UnavailableMcpServers.Should().ContainKey("gitlab").WhoseValue.Should().Be("needs-auth");
        result.UnavailableMcpServers.Should().NotContainKeys("sonarqube", "old", "slow");
        ctx.Server.Requests.Should().Contain(r => r.Path == "/api/mcp" && r.RequestUri!.Query.Contains("location%5Bdirectory%5D="),
            "the status is the workspace location's");

        sink.Events.Count(e => e.MessageTemplate.Text.Contains("MCP server unavailable")).Should().Be(3);
    }

    [Fact]
    public async Task ToolErrorAuth_GivesFailedAuth1_AndLogsMcpCallFailedWarning()
    {
        var (ctx, sink) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { }, error: "Error: 401 Unauthorized")
        });
        ctx.Server.McpServers = [("sonarqube", "connected")];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        var counts = result.ToolCalls!["sonarqube/get_issues"];
        counts.Calls.Should().Be(1);
        counts.FailedAuth.Should().Be(1);
        counts.FailedConnection.Should().Be(0);
        counts.FailedOther.Should().Be(0);
        sink.Events.Count(e => e.MessageTemplate.Text.Contains("MCP call failed")).Should().Be(1);
    }

    [Fact]
    public async Task CodeModeExecute_CountsItsNestedMcpCalls_AndTheirFailures()
    {
        var (ctx, _) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s =>
            [
                FakeEvents.ToolStarted(s, "c1", "execute"),
                FakeEvents.ToolCalled(s, "c1", new { code = "await tools.my_echo.echo_text({text:'hi'})" }),
                FakeEvents.ToolSucceeded(s, "c1", new
                {
                    toolCalls = new object[]
                    {
                        new { tool = "my_echo.echo_text", status = "completed", input = new { text = "hi" } },
                        new { tool = "my_echo.fail_tool", status = "error" },
                        new { tool = "read", status = "completed" },
                    },
                    truncated = false
                }),
            ]
        });
        ctx.Server.McpServers = [("my.echo", "connected")];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.ToolCalls.Should().NotBeNull();
        result.ToolCalls!.Keys.Should().BeEquivalentTo("my.echo/echo_text", "my.echo/fail_tool");
        result.ToolCalls["my.echo/echo_text"].Calls.Should().Be(1);
        result.ToolCalls["my.echo/fail_tool"].Calls.Should().Be(1);
        result.ToolCalls["my.echo/fail_tool"].FailedOther.Should().Be(1, "Code Mode reports no error text for a nested failure");
    }

    [Fact]
    public async Task SubagentsToolCalls_AreNotTheCallsOwn()
    {
        var (ctx, _) = CreateContextWithCaptureSink(new FakeRun
        {
            Subagent = new FakeSubagent("ses_child",
                new FakeRun { Events = s => FakeEvents.Tool(s, "c9", "sonarqube_get_issues", new { }) },
                new FakeRun { Reply = ["done"] })
        });
        ctx.Server.McpServers = [("sonarqube", "connected")];

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.ToolCalls.Should().BeNull("v1 counted the call's own session only, and so does v2");
    }

    [Theory]
    [InlineData("""{"mcp":{"servers":{"sonarqube":{"type":"remote","url":"u"}}}}""")]
    [InlineData("""{"mcp":{"sonarqube":{"type":"remote","url":"u"}}}""")]
    public async Task McpStatus404_ConfigFileFallback_SplitsToolKey(string config)
    {
        var (ctx, _) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { })
        });
        ctx.Server.McpServers = null;
        await File.WriteAllTextAsync(ctx.Provider.McpConfigPathOverride!, config);
        try
        {
            var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

            result.ToolCalls.Should().NotBeNull();
            result.ToolCalls!["sonarqube/get_issues"].Calls.Should().Be(1);
        }
        finally
        {
            File.Delete(ctx.Provider.McpConfigPathOverride!);
        }
    }

    [Fact]
    public async Task McpStatus404_NoConfigFile_WarningLoggedOnce_NothingCounted()
    {
        var (ctx, sink) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { })
        });
        ctx.Server.McpServers = null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);

        result.ToolCalls.Should().BeNull("no server names → no counts");
        sink.Events
            .Count(e => e.MessageTemplate.Text.Contains("OpenCode MCP server names unavailable"))
            .Should().Be(1, "warning must be logged exactly once per invocation");
    }

    // ── A failed status call ─────────────────────────────────────────────

    private static Func<HttpRequestMessage, HttpResponseMessage?> OnMcpStatus(Func<HttpResponseMessage> answer) =>
        request => request.RequestUri!.AbsolutePath == "/api/mcp" ? answer() : null;

    [Fact]
    public async Task McpStatusWithoutAServerList_CallStillSucceeds()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.Intercept = OnMcpStatus(() => FakeOpenCodeServer.Json(new { data = (object?)null }));

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        result.OutputLines.Should().Equal("ok");
        // Only the log tells a missing list from a failed request: both leave the call without server statuses.
        ctx.LoggerMock.Verify(l => l.Debug("GET /api/mcp returned no server list"), Times.Once);
        ctx.LoggerMock.Verify(l => l.Debug(It.IsAny<Exception>(), "GET /api/mcp failed"), Times.Never);
    }

    [Theory]
    [InlineData(false)] // the connection fails
    [InlineData(true)]  // the request times out; the caller did not cancel
    public async Task McpStatusRequestThrows_CallStillSucceeds(bool timesOut)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        Exception failure = timesOut ? new TaskCanceledException() : new HttpRequestException("The connection was reset");
        ctx.Server.Intercept = OnMcpStatus(() => throw failure);

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        result.OutputLines.Should().Equal("ok");
        ctx.LoggerMock.Verify(l => l.Debug(It.IsAny<Exception>(), "GET /api/mcp failed"), Times.Once);
    }

    [Fact]
    public async Task CallerCancellationDuringTheMcpStatusCall_Propagates()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        using var cts = new CancellationTokenSource();
        ctx.Server.Intercept = OnMcpStatus(() =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await FluentActions
            .Awaiting(() => ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        ctx.Server.Requests.Should().Contain(r => r.Path == "/api/mcp", "the status call itself was cancelled");
    }

    [Fact]
    public async Task EnvironmentVariables_MaskedInMcpCallFailedLog()
    {
        const string secret = "s3cr3t_token";
        var (ctx, sink) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { }, error: $"Token {secret} failed")
        });
        ctx.Server.McpServers = [("sonarqube", "connected")];

        var request = new AgentRequest
        {
            Prompt = "test",
            WorkspacePath = Path.GetTempPath(),
            Timeout = TimeSpan.FromMinutes(5),
            EnvironmentVariables = new Dictionary<string, string> { ["API_KEY"] = secret }
        };

        await ctx.Provider.ExecuteAsync(request, CancellationToken.None);

        var failedEvent = sink.Events.Single(e => e.MessageTemplate.Text.Contains("MCP call failed"));
        var loggedError = failedEvent.Properties["McpError"].ToString().Trim('"');
        loggedError.Should().NotContain(secret, "secret must be replaced with ***");
        loggedError.Should().Contain("***");
    }

    [Theory]
    [InlineData(false)] // a consolidation call: no environment secrets
    [InlineData(true)]  // a pipeline call: the project's secrets are masked too
    public async Task McpServerCredentials_MaskedInMcpCallFailedLog(bool withEnvironmentSecrets)
    {
        var (ctx, sink) = CreateContextWithCaptureSink(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { }, error: McpCredentials.ErrorText + " projectSecret123")
        }, McpCredentials.Secrets);
        ctx.Server.McpServers = [("sonarqube", "connected")];

        await ctx.Provider.ExecuteAsync(new AgentRequest
        {
            Prompt = "test",
            WorkspacePath = Path.GetTempPath(),
            Timeout = TimeSpan.FromMinutes(5),
            EnvironmentVariables = withEnvironmentSecrets
                ? new Dictionary<string, string> { ["API_KEY"] = "projectSecret123" }
                : null
        }, CancellationToken.None);

        var failedEvent = sink.Events.Single(e => e.MessageTemplate.Text.Contains("MCP call failed"));
        failedEvent.Properties["McpError"].ToString().Trim('"')
            .Should().Be(McpCredentials.MaskedErrorText + (withEnvironmentSecrets ? " ***" : " projectSecret123"));
    }
}

/// <summary>
/// Simple in-memory Serilog sink for capturing log events in OpenCode MCP tests.
/// </summary>
internal sealed class OpenCodeCaptureSink : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();
    public IReadOnlyCollection<LogEvent> Events => _events;
    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
}
