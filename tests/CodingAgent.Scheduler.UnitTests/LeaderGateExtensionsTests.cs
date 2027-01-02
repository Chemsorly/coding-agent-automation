using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Scheduler.Services;
using Xunit;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>Tests for <see cref="LeaderGateExtensions.LinkWithStopToken"/>.</summary>
public sealed class LeaderGateExtensionsTests
{
    [Fact]
    public void WithoutGate_CancelsWhenStopTokenIsCancelled()
    {
        using var stop = new CancellationTokenSource();
        using var linked = ((ILeaderGate?)null).LinkWithStopToken(stop.Token);

        stop.Cancel();

        linked.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void WithGate_CancelsWhenLeaderLeaseIsLost()
    {
        using var stop = new CancellationTokenSource();
        var gate = new ScriptedLeaderGate();
        using var linked = gate.LinkWithStopToken(stop.Token);

        gate.LoseLease();

        linked.IsCancellationRequested.Should().BeTrue();
        stop.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void WithGate_CancelsWhenStopTokenIsCancelled()
    {
        using var stop = new CancellationTokenSource();
        var gate = new ScriptedLeaderGate();
        using var linked = gate.LinkWithStopToken(stop.Token);

        stop.Cancel();

        linked.IsCancellationRequested.Should().BeTrue("host shutdown must still cancel a gate-linked tick");
    }

    [Fact]
    public void WithGate_StaysUncancelledWhileLeaseAndHostStopStayLive()
    {
        using var stop = new CancellationTokenSource();
        var gate = new ScriptedLeaderGate();
        using var linked = gate.LinkWithStopToken(stop.Token);

        linked.IsCancellationRequested.Should().BeFalse();
    }
}
