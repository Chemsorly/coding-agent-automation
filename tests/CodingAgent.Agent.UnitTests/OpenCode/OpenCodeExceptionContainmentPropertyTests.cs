using System.Net.Sockets;
using System.Text.Json;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Property 11: any exception a server call throws, other than the caller's own cancellation, ends the call with a
/// failure result instead of escaping; the caller's cancellation propagates.
/// Feature: opencode-agent-executor
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "11")]
public class OpenCodeExceptionContainmentPropertyTests
{
    private static FakeContext ThrowingOn(string pathSuffix, Exception exception)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.Intercept = request =>
            request.RequestUri!.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal) && request.Method == HttpMethod.Post
                ? throw exception
                : null;
        return ctx;
    }

    [Property(Arbitrary = [typeof(ExceptionContainmentArbitrary)], MaxTest = 20)]
    public async Task AnyNonCancellationException_FromThePrompt_IsCaughtAndReturnedAsAgentResult(ThrowingExceptionOutcome outcome)
    {
        var ctx = ThrowingOn("/prompt", outcome.ExceptionToThrow);

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(timeout: TimeSpan.FromSeconds(30)), CancellationToken.None);

        Assert.NotEqual(ExitCodes.Success, result.ExitCode);
        Assert.NotEmpty(result.OutputLines);
    }

    [Property(Arbitrary = [typeof(ExceptionContainmentArbitrary)], MaxTest = 20)]
    public async Task AnyNonCancellationException_WhileWaiting_IsCaughtAndReturnedAsAgentResult(ThrowingExceptionOutcome outcome)
    {
        var ctx = ThrowingOn("/wait", outcome.ExceptionToThrow);

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(timeout: TimeSpan.FromSeconds(30)), CancellationToken.None);

        Assert.NotEqual(ExitCodes.Success, result.ExitCode);
        Assert.NotEmpty(result.OutputLines);
    }

    [Property(Arbitrary = [typeof(ExceptionContainmentArbitrary)], MaxTest = 20)]
    public async Task AnyNonCancellationException_DuringSessionCreate_IsCaughtAndReturnedAsAgentResult(ThrowingExceptionOutcome outcome)
    {
        var ctx = ThrowingOn("/api/session", outcome.ExceptionToThrow);

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(timeout: TimeSpan.FromSeconds(30)), CancellationToken.None);

        Assert.NotEqual(ExitCodes.Success, result.ExitCode);
    }

    [Property(Arbitrary = [typeof(ExceptionContainmentArbitrary)], MaxTest = 10)]
    public async Task CallerCancellation_PropagatesOperationCanceledException(CallerCancellationOutcome outcome)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Gate = new TaskCompletionSource() });
        using var cts = new CancellationTokenSource();

        var execution = ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), cts.Token);
        await OpenCodeSessionStatusTests.WaitUntilAsync(() => ctx.Server.Requests.Any(r => r.Path.EndsWith("/wait", StringComparison.Ordinal)));
        cts.CancelAfter(TimeSpan.FromMilliseconds(outcome.DelayBeforeCancelMs));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }
}

public sealed class ThrowingExceptionOutcome
{
    public required Exception ExceptionToThrow { get; init; }

    public override string ToString() =>
        $"ThrowingExceptionOutcome({ExceptionToThrow.GetType().Name}: {ExceptionToThrow.Message})";
}

/// <summary>
/// Represents a caller cancellation scenario with a delay before cancellation fires.
/// </summary>
public sealed class CallerCancellationOutcome
{
    /// <summary>Delay in milliseconds between the message request starting and the caller cancelling the token.</summary>
    public required int DelayBeforeCancelMs { get; init; }

    public override string ToString() =>
        $"CallerCancellationOutcome(DelayMs={DelayBeforeCancelMs})";
}

// ── Arbitrary generators ────────────────────────────────────────────────────

/// <summary>
/// FsCheck arbitrary generators for exception containment property tests.
/// Generates various exception types that could be thrown during HTTP operations.
/// </summary>
public static class ExceptionContainmentArbitrary
{
    /// <summary>
    /// Pool of exception instances that could occur during HTTP operations.
    /// Excludes OperationCanceledException (tested separately).
    /// </summary>
    private static readonly Exception[] ExceptionPool =
    [
        new HttpRequestException("Connection refused"),
        new HttpRequestException("Name resolution failed"),
        new HttpRequestException("SSL connection error"),
        new IOException("Network stream closed unexpectedly"),
        new IOException("Unable to read data from the transport connection"),
        new TimeoutException("The operation has timed out"),
        new InvalidOperationException("Invalid state"),
        new InvalidOperationException("The request was already sent"),
        new JsonException("Unexpected character"),
        new JsonException("Invalid JSON token"),
        new ArgumentException("Invalid URI format"),
        new NotSupportedException("Protocol not supported"),
        new ObjectDisposedException("HttpClient"),
        new TaskCanceledException("A task was canceled.", new TimeoutException()),
        new FormatException("Input string was not in a correct format"),
        new UriFormatException("Invalid URI: The hostname could not be parsed"),
        new OutOfMemoryException("Insufficient memory"),
        new SocketException(10061), // Connection refused
        new NullReferenceException("Object reference not set"),
        new IndexOutOfRangeException("Index was outside the bounds")
    ];

    /// <summary>
    /// Generates various exception types that could occur during ExecuteAsync.
    /// Excludes OperationCanceledException (tested separately).
    /// </summary>
    public static Arbitrary<ThrowingExceptionOutcome> ThrowingExceptionOutcomeArb()
    {
        var gen =
            from idx in FsCheck.Fluent.Gen.Choose(0, ExceptionPool.Length - 1)
            select new ThrowingExceptionOutcome { ExceptionToThrow = ExceptionPool[idx] };

        return gen.ToArbitrary();
    }

    /// <summary>
    /// Generates the delay between the message request reaching the handler and the caller's
    /// cancel. The test starts the delay only after the request arrives, so every value cancels
    /// mid-request.
    /// </summary>
    public static Arbitrary<CallerCancellationOutcome> CallerCancellationOutcomeArb()
    {
        var gen =
            from delayMs in FsCheck.Fluent.Gen.Choose(0, 50)
            select new CallerCancellationOutcome { DelayBeforeCancelMs = delayMs };

        return gen.ToArbitrary();
    }
}

// ── Custom handlers for exception testing ───────────────────────────────────

