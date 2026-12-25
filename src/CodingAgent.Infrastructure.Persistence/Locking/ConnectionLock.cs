namespace CodingAgent.Infrastructure.Locking;

/// <summary>
/// Spec 062 DD3: one change of connections, their owners and the templates and projects that name them at a time, across
/// all API replicas, and no new job in between. A rule that reads one row and writes another only holds while nobody
/// changes the first in between.
/// </summary>
public sealed class ConnectionLock(IDistributedLockProvider locks, TimeProvider time, TimeSpan? wait = null)
{
    public const string LockName = "connection-bindings";

    /// <summary>What the user of a request that waited too long reads (409).</summary>
    public const string BusyText = "Another change is being saved. Try again.";

    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Lets one caller of this process wait at the database. Each waiter there holds a pooled connection and asks again only
    /// every two seconds, so many parallel saves could use up the replica's connections.
    /// </summary>
    private readonly SemaphoreSlim _localTurn = new(1, 1);

    /// <summary>The hold the current call runs in. An object that ends, because a task started inside can outlive the hold.</summary>
    private readonly AsyncLocal<Hold?> _current = new();

    private sealed class Hold
    {
        public volatile bool HasEnded;
    }

    /// <summary>
    /// Runs <paramref name="action"/> while holding the lock, or answers with <paramref name="busy"/> when it is not free
    /// within the wait. Inside an action that already holds it, for example the start of a brain review that creates its job,
    /// the action runs at once.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> action, Func<T> busy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(busy);
        if (_current.Value is { HasEnded: false })
            return await action();

        using var timeout = new CancellationTokenSource(wait ?? DefaultWait, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        if (!await TryAsync(() => _localTurn.WaitAsync(either.Token), timeout.Token, ct))
            return busy();
        try
        {
            IAsyncDisposable? handle = null;
            if (!await TryAsync(async () => handle = await locks.AcquireAsync(LockName, either.Token), timeout.Token, ct))
                return busy();
            await using (handle)
            {
                var hold = _current.Value = new Hold();
                try
                {
                    return await action();
                }
                finally
                {
                    hold.HasEnded = true;
                }
            }
        }
        finally
        {
            _localTurn.Release();
        }
    }

    /// <summary>False when the wait ran out; a cancellation by the caller still throws.</summary>
    private static async Task<bool> TryAsync(Func<Task> acquire, CancellationToken timeout, CancellationToken ct)
    {
        try
        {
            await acquire();
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
