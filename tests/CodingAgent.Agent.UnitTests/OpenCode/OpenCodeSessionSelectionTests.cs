using System.Net;
using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Which session a call prompts (Property 3): an explicit <c>ResumeSessionId</c>, the workspace's main session for
/// <c>UseResume</c>, or a fresh one.
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "3")]
public class OpenCodeSessionSelectionTests
{
    private static IEnumerable<string> PromptPaths(FakeContext ctx) =>
        ctx.Server.Requests.Where(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal)).Select(r => r.Path);

    private static int Creates(FakeContext ctx) =>
        ctx.Server.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/api/session");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumeSessionId_Provided_UsesProvidedId_RegardlessOfUseResume(bool useResume)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(workspacePath: "/other"), CancellationToken.None);

        var result = await ctx.Provider.ExecuteAsync(
            OpenCodeTestHelpers.CreateRequest(useResume: useResume, resumeSessionId: "ses_1"), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.Success);
        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_1/prompt");
        Creates(ctx).Should().Be(1);
    }

    [Fact]
    public async Task UseResume_True_ExistingSession_ReusesExistingSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: false), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_1/prompt");
        (await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None)).Should().Be("ses_1");
    }

    [Fact]
    public async Task UseResume_True_NoExistingSession_CreatesNewSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        Creates(ctx).Should().Be(1);
        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt");
    }

    [Fact]
    public async Task UseResume_False_ExistingSession_CreatesNewSession_KeepsTheMainOne()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_2/prompt");
        (await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None)).Should().Be("ses_1",
            "an isolated call does not replace the workspace's main conversation");
    }

    [Fact]
    public async Task UseResume_True_DifferentWorkspace_CreatesNewSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        var other = Path.Combine(Path.GetTempPath(), "other-workspace");

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true, workspacePath: other), CancellationToken.None);

        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_2/prompt");
        ctx.Server.Session("ses_2").Directory.Should().Be(Path.GetFullPath(other));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task UseResume_True_StaleSession_EvictsTheCache_SoTheNextCallStartsFresh(HttpStatusCode status)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        // e.g. the OpenCode server restarted and lost the session
        ctx.Server.PromptFailure = (status, """{"_tag":"SessionNotFoundError","message":"Session not found: ses_1"}""");
        var stale = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);
        ctx.Server.PromptFailure = null;
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        stale.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        stale.ErrorCategory.Should().Be(CodingAgent.Pipeline.Models.AgentErrorCategory.None);
        PromptPaths(ctx).Should().Equal("/api/session/ses_1/prompt", "/api/session/ses_1/prompt", "/api/session/ses_2/prompt");
    }

    [Fact]
    public async Task UseResume_False_NotFoundOnAnIsolatedSession_KeepsTheMainSession()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        // A 404 on the isolated call's own session says nothing about the workspace's main session.
        ctx.Server.PromptFailure = (HttpStatusCode.NotFound, """{"_tag":"SessionNotFoundError","message":"Session not found"}""");
        var isolated = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: false), CancellationToken.None);
        ctx.Server.PromptFailure = null;
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        isolated.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        PromptPaths(ctx).Should().Equal(
            "/api/session/ses_1/prompt", "/api/session/ses_2/prompt", "/api/session/ses_1/prompt");
    }

    [Fact]
    public async Task SessionCreationFails_ReturnsAFailure_WithoutAPrompt()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.CreateSessionFailure = HttpStatusCode.InternalServerError;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().Equal("Failed to establish OpenCode session");
        PromptPaths(ctx).Should().BeEmpty();
    }
}
