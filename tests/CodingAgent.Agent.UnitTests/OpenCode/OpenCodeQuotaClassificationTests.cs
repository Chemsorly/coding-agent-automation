using System.Net;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Spec 056 req 5.4: a run that failed because the provider account's quota or credit is used up pauses the
/// credential; the error's type, message and the provider's response body are read, not only the status. Error shapes
/// as OpenCode 2.5.1 records them (<c>{"type": "provider.quota", "message", "status", "response": {"body"}}</c>).
/// </summary>
public class OpenCodeQuotaClassificationTests
{
    private static async Task<AgentResult> RunFailingWith(object error)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Error = error });
        return await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest("p"), CancellationToken.None);
    }

    [Fact]
    public async Task ProviderQuotaType_IsQuota()
    {
        // What OpenCode 2.5.1 records for an OpenAI-style insufficient_quota answer.
        var result = await RunFailingWith(FakeEvents.Error("provider.quota", "You exceeded your current quota", 429,
            """{"error": {"message": "You exceeded your current quota", "type": "insufficient_quota", "code": "insufficient_quota"}}"""));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
        result.ProviderFailure!.Category.Should().Be(AgentProviderFailure.QuotaExhausted);
        result.ProviderFailure.ResetsAt.Should().BeNull();
        result.ProviderFailure.Detail.Should().Contain("You exceeded your current quota").And.Contain("insufficient_quota");
    }

    [Fact]
    public async Task QuotaExceededMessageWithoutStatus_IsQuota()
    {
        var result = await RunFailingWith(FakeEvents.Error("provider.error", "Quota exceeded. Check your plan and billing details."));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
    }

    [Theory]
    [InlineData("insufficient_quota")]
    [InlineData("credit_balance_exhausted")]
    [InlineData("organization_spend_limit_exceeded")]
    [InlineData("project_spend_limit_exceeded")]
    [InlineData("organization_usage_limit_exceeded")]
    [InlineData("enforced_spend_limit_reached")]
    public async Task QuotaCodeInTheResponseBody_IsQuota_EvenWithA429(string code)
    {
        var result = await RunFailingWith(FakeEvents.Error("provider.rate-limit", "Request failed", 429,
            $$$"""{"error":{"type":"{{{code}}}","message":"limit"}}"""));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
        result.ProviderFailure!.Detail.Should().Contain(code);
    }

    [Fact]
    public async Task CreditBalanceTooLow_IsQuota()
    {
        var result = await RunFailingWith(FakeEvents.Error("provider.error", "Your credit balance is too low to access the Anthropic API.", 400));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
    }

    [Theory]
    [InlineData("provider.auth", 401)]
    [InlineData("provider.error", 403)]
    public async Task AuthErrors_AreAuth(string type, int status)
    {
        var result = await RunFailingWith(FakeEvents.Error(type, "Invalid API key", status));

        result.ErrorCategory.Should().Be(AgentErrorCategory.PermanentAuthFailure);
        result.ProviderFailure!.Category.Should().Be(AgentProviderFailure.AuthFailed);
    }

    [Theory]
    [InlineData("provider.rate-limit", 429, AgentErrorCategory.ProviderRateLimit)]
    [InlineData("provider.error", 503, AgentErrorCategory.ProviderOverload)]
    public async Task TransientErrors_RecordNoProviderFailure(string type, int status, AgentErrorCategory expected)
    {
        var result = await RunFailingWith(FakeEvents.Error(type, "try later", status));

        result.ErrorCategory.Should().Be(expected);
        result.ProviderFailure.Should().BeNull();
    }

    [Fact]
    public async Task HttpErrorOfThePromptRequest_WithAQuotaBody_IsQuota()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.PromptFailure = (HttpStatusCode.TooManyRequests, """{"error":{"type":"insufficient_quota","message":"You exceeded your current quota"}}""");

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        result.ExitCode.Should().Be(ExitCodes.GeneralFailure);
        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
        result.ProviderFailure!.Detail.Should().StartWith("HTTP 429:");
    }

    [Fact]
    public async Task QuotaTextWithResetTime_PausesUntilThatTime()
    {
        var result = await RunFailingWith(FakeEvents.Error("provider.quota",
            "You've reached your weekly usage limit for your plan. Your limit resets at 2099-01-02T03:04:05.678Z. Please wait for the window to reset."));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
        result.ProviderFailure!.ResetsAt.Should().Be(new DateTimeOffset(2099, 1, 2, 3, 4, 5, 678, TimeSpan.Zero));
    }

    [Fact]
    public async Task QuotaTextWithPastResetTime_HasNoResetTime()
    {
        var result = await RunFailingWith(FakeEvents.Error("provider.quota",
            "You've reached your weekly usage limit for your plan. Your limit resets at 2001-01-02T03:04:05Z. Please wait for the window to reset."));

        result.ErrorCategory.Should().Be(AgentErrorCategory.ProviderQuotaExhausted);
        result.ProviderFailure!.ResetsAt.Should().BeNull();
    }
}
