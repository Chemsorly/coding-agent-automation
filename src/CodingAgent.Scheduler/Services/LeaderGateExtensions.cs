using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Scheduler.Services;

/// <summary>
/// Helpers for linking the Scheduler's background work to the current leadership term.
/// </summary>
internal static class LeaderGateExtensions
{
    /// <summary>
    /// Returns a token source whose token is cancelled when <paramref name="stoppingToken"/> is cancelled or,
    /// when a gate is present, when its <see cref="ILeaderGate.LeaderToken"/> is cancelled. Without a gate the
    /// token follows the host stop token only.
    /// </summary>
    public static CancellationTokenSource LinkWithStopToken(
        this ILeaderGate? leaderGate, CancellationToken stoppingToken) =>
        leaderGate is null
            ? CancellationTokenSource.CreateLinkedTokenSource(stoppingToken)
            : CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, leaderGate.LeaderToken);
}
