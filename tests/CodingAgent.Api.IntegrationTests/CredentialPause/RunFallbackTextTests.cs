using AwesomeAssertions;
using CodingAgent.Api.Ui;
using CodingAgent.Pipeline.Models;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

public sealed class RunFallbackTextTests
{
    private static AgentRouteSnapshot BaseRoute() =>
        new("p-key", "Claude key", "claude", "sonnet", "auto", AgentRouteSource.GlobalDefault);

    [Fact]
    public void MainRoute_HasNoText_Spec061Req5_9()
    {
        RunFallbackText.For(BaseRoute(), "claude-api-key").Should().BeNull();
        RunFallbackText.For(null, "claude-api-key").Should().BeNull();
    }

    [Fact]
    public void DispatchFallback_NamesThePausedCredentialAndTheReason_Spec061Req5_9()
    {
        var route = BaseRoute() with
        {
            IsFallback = true,
            FallbackReason = "quota_exhausted",
            FallbackFrom = "claude-subscription",
        };

        RunFallbackText.For(route, "claude-api-key").Should().Be("Fallback: Claude subscription paused (quota used up)");
    }

    [Fact]
    public void InRunSwitch_NamesTheStepTheTimeAndTheRefusedCredential_Spec061Req5_9()
    {
        var route = BaseRoute() with
        {
            IsFallback = true,
            FallbackFrom = "claude-subscription",
            FallbackReason = "auth_failed",
            SwitchedAtStep = "quality_gate",
            SwitchedAt = new DateTimeOffset(2026, 12, 18, 14, 2, 0, TimeSpan.Zero),
        };

        RunFallbackText.For(route, "claude-api-key").Should()
            .Be("Switched to Claude API key at quality gate, 14:02 UTC: Claude subscription refused the call (login rejected)");
    }

    [Fact]
    public void WithoutFallbackFrom_NamesTheCredentialItRunsOn_Spec061Req5_9()
    {
        var dispatch = BaseRoute() with { IsFallback = true, FallbackReason = "quota_exhausted" };
        RunFallbackText.For(dispatch, "claude-api-key").Should()
            .Be("Fallback route on Claude API key: the main route's credential was paused (quota used up)");

        var switched = dispatch with
        {
            SwitchedAtStep = "codegen",
            SwitchedAt = new DateTimeOffset(2026, 12, 18, 14, 2, 0, TimeSpan.Zero),
        };
        RunFallbackText.For(switched, "claude-api-key").Should()
            .Be("Switched to Claude API key at codegen, 14:02 UTC (quota used up)");
    }

    [Fact]
    public void AnOpenCodeBackend_IsNamedByItsDisplayName_Spec061Req2_1()
    {
        var route = BaseRoute() with { IsFallback = true, FallbackFrom = "opencode:commandcode" };

        RunFallbackText.For(route, "claude-api-key").Should().Be("Fallback: OpenCode · commandcode paused");
    }
}
