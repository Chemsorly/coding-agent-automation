using System.Net;
using System.Text;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Property 1: the exit code of a call — 0 for a run that succeeded, 1 for an HTTP error, an unreadable outcome or a
/// failed session creation, 124 when the request's timeout expires.
/// Feature: opencode-agent-executor
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "1")]
public class OpenCodeExitCodePropertyTests
{
    [Property(Arbitrary = [typeof(ExitCodeArbitrary)], MaxTest = 20)]
    public async Task SuccessfulRun_ReturnsExitCodeZero_AndItsReply(SuccessOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = outcome.Parts });

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: outcome.Prompt), CancellationToken.None);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        // The provider strips terminal codes from each line, bare cursor codes such as "[B" at a line end included,
        // and the generated text can form one from '[' and a letter.
        Assert.Equal(string.Join("\n", outcome.Parts.Select(AnsiStripper.Strip)), string.Join("\n", result.OutputLines));
    }

    [Property(Arbitrary = [typeof(ExitCodeArbitrary)], MaxTest = 20)]
    public async Task HttpErrorOfThePrompt_ReturnsExitCodeOne(HttpErrorOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.PromptFailure = (outcome.StatusCode, outcome.ResponseBody);

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: "test prompt"), CancellationToken.None);

        Assert.Equal(ExitCodes.GeneralFailure, result.ExitCode);
        Assert.NotEmpty(result.OutputLines);
    }

    [Property(Arbitrary = [typeof(ExitCodeArbitrary)], MaxTest = 10)]
    public async Task TimeoutExpiration_ReturnsExitCode124(TimeoutOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = new TaskCompletionSource() });

        var result = await ctx.Provider.ExecuteAsync(
            OpenCodeTestHelpers.CreateRequest(prompt: "test prompt", timeout: TimeSpan.FromMilliseconds(outcome.TimeoutMs)),
            CancellationToken.None);

        Assert.Equal(ExitCodes.Timeout, result.ExitCode);
    }

    [Property(Arbitrary = [typeof(ExitCodeArbitrary)], MaxTest = 20)]
    public async Task MalformedMessages_ReturnExitCodeOne(MalformedJsonOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/message", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(outcome.MalformedJson, Encoding.UTF8, "application/json") }
            : null;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: "test prompt"), CancellationToken.None);

        Assert.Equal(ExitCodes.GeneralFailure, result.ExitCode);
        Assert.NotEmpty(result.OutputLines);
    }

    [Property(Arbitrary = [typeof(ExitCodeArbitrary)], MaxTest = 20)]
    public async Task SessionCreationFailure_ReturnsExitCodeOne(SessionFailureOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.CreateSessionFailure = outcome.StatusCode;

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: "test prompt"), CancellationToken.None);

        Assert.Equal(ExitCodes.GeneralFailure, result.ExitCode);
    }
}

public sealed class SuccessOutcome
{
    public required string Prompt { get; init; }
    public required IReadOnlyList<string> Parts { get; init; }

    public override string ToString() =>
        $"SuccessOutcome(Prompt.Length={Prompt.Length}, Parts={Parts.Count})";
}

/// <summary>
/// Represents an HTTP error outcome (4xx/5xx status code).
/// </summary>
public sealed class HttpErrorOutcome
{
    public required HttpStatusCode StatusCode { get; init; }
    public required string ResponseBody { get; init; }

    public override string ToString() =>
        $"HttpErrorOutcome(Status={(int)StatusCode}, Body.Length={ResponseBody.Length})";
}

/// <summary>
/// Represents a timeout outcome where the request exceeds the configured timeout.
/// </summary>
public sealed class TimeoutOutcome
{
    /// <summary>Timeout in milliseconds (very short to trigger timeout).</summary>
    public required int TimeoutMs { get; init; }

    /// <summary>Delay in milliseconds (longer than timeout to ensure timeout fires).</summary>
    public required int DelayMs { get; init; }

    public override string ToString() =>
        $"TimeoutOutcome(TimeoutMs={TimeoutMs}, DelayMs={DelayMs})";
}

/// <summary>
/// Represents a malformed JSON response outcome.
/// </summary>
public sealed class MalformedJsonOutcome
{
    public required string MalformedJson { get; init; }

    public override string ToString() =>
        $"MalformedJsonOutcome(Json.Length={MalformedJson.Length})";
}

/// <summary>
/// Represents a session creation failure outcome.
/// </summary>
public sealed class SessionFailureOutcome
{
    public required HttpStatusCode StatusCode { get; init; }
    public required string ResponseBody { get; init; }

    public override string ToString() =>
        $"SessionFailureOutcome(Status={(int)StatusCode}, Body.Length={ResponseBody.Length})";
}

// ── Arbitrary generators ────────────────────────────────────────────────────

/// <summary>
/// FsCheck arbitrary generators for exit code property tests.
/// Generates realistic execution outcomes for each failure category.
/// </summary>
public static class ExitCodeArbitrary
{
    private static readonly char[] SafeChars =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 .,;:!?-_=+()[]{}/<>@#$%^&*~"
            .ToCharArray();

    private static Gen<string> SafeTextGen()
    {
        return
            from len in Gen.Choose(1, 60)
            from chars in Gen.ArrayOf(Gen.Elements(SafeChars), len)
            select new string(chars);
    }

    /// <summary>
    /// Generates a successful outcome with valid response parts.
    /// </summary>
    public static Arbitrary<SuccessOutcome> SuccessOutcomeArb()
    {
        var gen =
            from prompt in SafeTextGen()
            from partCount in Gen.Choose(1, 5)
            from texts in Gen.ArrayOf(SafeTextGen(), partCount)
            let parts = texts.ToList()
            select new SuccessOutcome { Prompt = prompt, Parts = parts };

        return gen.ToArbitrary();
    }

    /// <summary>
    /// Generates HTTP error outcomes with 4xx/5xx status codes.
    /// </summary>
    public static Arbitrary<HttpErrorOutcome> HttpErrorOutcomeArb()
    {
        var errorCodes = new[]
        {
            HttpStatusCode.BadRequest,           // 400
            HttpStatusCode.Unauthorized,         // 401
            HttpStatusCode.Forbidden,            // 403
            HttpStatusCode.NotFound,             // 404
            HttpStatusCode.MethodNotAllowed,     // 405
            HttpStatusCode.Conflict,             // 409
            HttpStatusCode.UnprocessableEntity,  // 422
            HttpStatusCode.TooManyRequests,      // 429
            HttpStatusCode.InternalServerError,  // 500
            HttpStatusCode.BadGateway,           // 502
            HttpStatusCode.ServiceUnavailable,   // 503
            HttpStatusCode.GatewayTimeout        // 504
        };

        var gen =
            from statusCode in Gen.Elements(errorCodes)
            from body in SafeTextGen()
            select new HttpErrorOutcome { StatusCode = statusCode, ResponseBody = body };

        return gen.ToArbitrary();
    }

    /// <summary>
    /// Generates timeout outcomes with realistic timeout values.
    /// The delay is infinite (handler blocks forever) — the CancellationTokenSource in
    /// production code fires deterministically after TimeoutMs.
    /// </summary>
    public static Arbitrary<TimeoutOutcome> TimeoutOutcomeArb()
    {
        var gen =
            from timeoutMs in Gen.Choose(50, 100)
            select new TimeoutOutcome
            {
                TimeoutMs = timeoutMs,
                DelayMs = Timeout.Infinite // Handler blocks forever; timeout CTS cancels it
            };

        return gen.ToArbitrary();
    }

    /// <summary>
    /// Generates malformed JSON strings that will fail deserialization.
    /// </summary>
    public static Arbitrary<MalformedJsonOutcome> MalformedJsonOutcomeArb()
    {
        var malformedJsons = new[]
        {
            "not json at all",
            "{invalid}",
            "{ \"parts\": \"not-an-array\" }",
            "{ \"parts\": [{ \"type\": 123 }] }",
            "<html>not json</html>",
            "undefined",
            "{ broken: json, }",
            "{'single': 'quotes'}",
            "[[[",
            "{ \"parts\": [{ \"type\": \"text\", \"text\": }] }"
        };

        var gen =
            from json in Gen.Elements(malformedJsons)
            select new MalformedJsonOutcome { MalformedJson = json };

        return gen.ToArbitrary();
    }

    /// <summary>
    /// Generates session creation failure outcomes with error status codes.
    /// </summary>
    public static Arbitrary<SessionFailureOutcome> SessionFailureOutcomeArb()
    {
        var errorCodes = new[]
        {
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden,
            HttpStatusCode.InternalServerError,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.GatewayTimeout
        };

        var gen =
            from statusCode in Gen.Elements(errorCodes)
            from body in SafeTextGen()
            select new SessionFailureOutcome { StatusCode = statusCode, ResponseBody = body };

        return gen.ToArbitrary();
    }
}

