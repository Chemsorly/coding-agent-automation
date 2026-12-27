using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>Helpers shared by the reconnect and re-registration tests.</summary>
internal static class ReconnectTestSupport
{
    /// <summary>Bound for awaits that must finish; only a hang detector.</summary>
    public static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    public static IHostApplicationLifetime CreateLifetime(
        CancellationToken applicationStopping = default, Action? stopApplication = null)
    {
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(applicationStopping);
        if (stopApplication is not null)
            lifetime.Setup(l => l.StopApplication()).Callback(stopApplication);
        return lifetime.Object;
    }

    /// <summary>Waits for <paramref name="condition"/>, up to <see cref="HangTimeout"/>.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(HangTimeout);
        while (!condition())
            await Task.Delay(5, timeout.Token);
    }
}
