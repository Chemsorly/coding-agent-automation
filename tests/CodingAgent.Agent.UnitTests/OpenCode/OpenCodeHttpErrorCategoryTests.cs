using System.Net;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// An HTTP error of the prompt request is a failed call whose category tells provider-side failures (rate limit,
/// overload, auth) from code-level ones; a missing session (404/410) also drops it from the workspace cache.
/// </summary>
[Trait("Feature", "opencode-http-error-category")]
public class OpenCodeHttpErrorCategoryTests
{
    private static async Task<AgentResult> PromptFailingWith(HttpStatusCode status, string body = "{\"error\":\"x\"}")
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.PromptFailure = (status, body);
        return await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, AgentErrorCategory.ProviderRateLimit)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AgentErrorCategory.ProviderOverload)]
    [InlineData(HttpStatusCode.Unauthorized, AgentErrorCategory.PermanentAuthFailure)]
    [InlineData(HttpStatusCode.Forbidden, AgentErrorCategory.PermanentAuthFailure)]
    [InlineData(HttpStatusCode.NotFound, AgentErrorCategory.None)]
    [InlineData(HttpStatusCode.InternalServerError, AgentErrorCategory.None)]
    [InlineData(HttpStatusCode.Conflict, AgentErrorCategory.None)]
    public async Task HttpErrorOfThePrompt_IsAFailure_WithItsCategory(HttpStatusCode status, AgentErrorCategory expected)
    {
        var result = await PromptFailingWith(status);

        result.ErrorCategory.Should().Be(expected);
        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.OutputLines.Should().ContainMatch($"*{(int)status}*");
    }

    [Fact]
    public async Task Success_HasNoCategoryClassification()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ErrorCategory.Should().Be(AgentErrorCategory.None);
        result.ExitCode.Should().Be(ExitCodes.Success);
    }

    [Fact]
    public async Task LongErrorBody_IsCutToAThousandCharacters()
    {
        var result = await PromptFailingWith(HttpStatusCode.InternalServerError, new string('x', 5000));

        result.OutputLines.Should().ContainSingle().Which.Length.Should().Be("HTTP 500: ".Length + 1000);
    }

    [Fact]
    public async Task NotFound_EvictsTheWorkspacesSession_ServerError_DoesNot()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        ctx.Server.PromptFailure = (HttpStatusCode.InternalServerError, "{}");
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);
        var afterServerError = await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None);

        ctx.Server.PromptFailure = (HttpStatusCode.NotFound, "{}");
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);
        var afterNotFound = await ctx.Provider.GetLatestSessionIdAsync(Path.GetTempPath(), CancellationToken.None);

        afterServerError.Should().Be("ses_1");
        afterNotFound.Should().BeNull();
    }
}
