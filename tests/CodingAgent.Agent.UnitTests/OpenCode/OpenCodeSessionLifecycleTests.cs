using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "8")]
public class OpenCodeSessionLifecycleTests
{
    private const string WorkspacePath = "/tmp/test-workspace";

    [Fact]
    public async Task EnsureSessionAsync_IsNoOp_MakesNoHttpCalls()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.EnsureSessionAsync(WorkspacePath, CancellationToken.None);

        ctx.Server.Requests.Should().BeEmpty();
        (await ctx.Provider.GetLatestSessionIdAsync(WorkspacePath, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetLatestSessionId_NoExecution_ReturnsNull()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        (await ctx.Provider.GetLatestSessionIdAsync(WorkspacePath, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task DisposeAsync_ClearsState_NoHttpCalls()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        var before = ctx.Server.Requests.Count;

        await ctx.Provider.DisposeAsync();

        (await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None)).Should().BeNull();
        ctx.Server.Requests.Count.Should().Be(before);
    }

    [Fact]
    public async Task ExecuteAsync_ClosesItsEventStream()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test"), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        ctx.Server.OpenStreams.Should().Be(0, "the event reader is torn down when the call ends");
    }

    [Fact]
    public async Task EventStreamUnavailable_CallStillCompletes()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EventStreamAvailable = false;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("test"), CancellationToken.None);

        result.ExitCode.Should().Be(0);
        result.OutputLines.Should().Equal("ok");
    }

    [Fact]
    public void SteeringAndMcpServers_ShareTheConfigFile_InTheParentOfEveryWorkspace()
    {
        // OpenCode v2 reads .opencode directories from a session's directory up to /, and no longer ~/.opencode for a
        // workspace outside the home directory.
        var provider = OpenCodeTestHelpers.CreateFake().Provider;

        provider.McpConfigPath.Should().Be("/app/workspaces/.opencode/opencode.json");
        $"{OpenCodeSteeringFiles.DefaultDirectory}/{OpenCodeSteeringFiles.ConfigFileName}".Should().Be(provider.McpConfigPath);
        CodingAgent.Pipeline.AgentDefaults.ChatWorkspacesRoot.Should().StartWith("/app/workspaces/");
        CodingAgent.Pipeline.AgentDefaults.ChatWorkspacePath.Should().StartWith("/app/workspaces/");
    }

    [Fact]
    public async Task SecondCall_DoesNotRetainFirstCallsState()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["first"], Events = s => [FakeEvents.StepStarted(s, "msg_1"), FakeEvents.StepStarted(s, "msg_2")] });
        ctx.Server.EnqueueRun(new FakeRun { Reply = ["second"], Events = s => [FakeEvents.StepStarted(s, "msg_3")] });

        var first = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("first"), CancellationToken.None);
        var second = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("second"), CancellationToken.None);

        first.OutputLines.Should().Equal("first");
        first.UsageDetails!.Turns.Should().Be(2);
        second.OutputLines.Should().Equal("second");
        second.UsageDetails!.Turns.Should().Be(1);
    }
}
