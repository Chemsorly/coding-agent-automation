using CodingAgent.Infrastructure.Locking;
using Microsoft.Extensions.Time.Testing;

namespace CodingAgent.Api.IntegrationTests;

/// <summary>
/// A <see cref="ConnectionLock"/> that does not depend on how fast the runner is: a free lock is always taken, and a held one
/// makes the caller busy at once. With a real wait of 50 ms, a runner that paused in between answered 409 for a free lock.
/// </summary>
internal static class TestConnectionLock
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    public static ConnectionLock Over(IDistributedLockProvider locks)
    {
        var time = new FakeTimeProvider();
        return new ConnectionLock(new WaitRunsOutWhenHeld(locks, time), time, Wait);
    }

    private sealed class WaitRunsOutWhenHeld(IDistributedLockProvider locks, FakeTimeProvider time) : IDistributedLockProvider
    {
        public Task<IAsyncDisposable> AcquireAsync(string lockName, CancellationToken ct = default)
        {
            var acquired = locks.AcquireAsync(lockName, ct);
            if (!acquired.IsCompleted)
                time.Advance(Wait);
            return acquired;
        }
    }
}
