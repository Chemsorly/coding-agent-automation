using AwesomeAssertions;
using CodingAgent.Infrastructure.Locking;
using Microsoft.Extensions.Time.Testing;

namespace CodingAgent.Infrastructure.UnitTests.Locking;

/// <summary>
/// Tests for <see cref="ConnectionLock"/>: one change of connections at a time, and a bounded wait. The wait runs on a fake
/// clock: with a real one of 50 ms, a runner that paused between the start of the wait and the free lock made the caller busy.
/// </summary>
public sealed class ConnectionLockTests
{
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(50);

    private readonly FakeTimeProvider _time = new();

    /// <summary>The in-process provider, counting the callers that ask it.</summary>
    private sealed class CountingProvider : IDistributedLockProvider
    {
        private readonly InProcessDistributedLockProvider _inner = new();
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<string> Names { get; } = [];

        public Task<IAsyncDisposable> AcquireAsync(string lockName, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            lock (Names) Names.Add(lockName);
            return _inner.AcquireAsync(lockName, ct);
        }
    }

    private static Task<string> SaveAsync(ConnectionLock sut, Task until, CancellationToken ct = default) =>
        sut.RunAsync(async () => { await until; return "saved"; }, () => "busy", ct);

    /// <summary>Lets the wait of a caller that is already in line run out. A call runs up to its wait before it returns its task.</summary>
    private async Task<string> AfterTheWaitAsync(Task<string> waiting)
    {
        waiting.IsCompleted.Should().BeFalse("the caller waits for the lock");
        _time.Advance(ShortWait);
        return await waiting;
    }

    [Fact]
    public async Task ASecondCaller_IsBusyAfterTheWait_AndDoesNotReachTheProvider()
    {
        var provider = new CountingProvider();
        var sut = new ConnectionLock(provider, _time, ShortWait);
        var release = new TaskCompletionSource();
        var first = SaveAsync(sut, release.Task);

        var waiting = Enumerable.Range(0, 5).Select(_ => SaveAsync(sut, Task.CompletedTask)).ToList();
        waiting.Should().OnlyContain(caller => !caller.IsCompleted);

        _time.Advance(ShortWait);
        var others = await Task.WhenAll(waiting);

        others.Should().OnlyContain(answer => answer == "busy");
        provider.Calls.Should().Be(1, "only one caller of a process waits at the database");
        provider.Names.Should().Equal("connection-bindings");
        release.SetResult();
        (await first).Should().Be("saved");
    }

    /// <summary>Another replica holds the database lock, not this process.</summary>
    [Fact]
    public async Task ACallerWhoseReplicaDoesNotGetTheLock_IsBusy_AndTheNextOneCanTryAgain()
    {
        var provider = new CountingProvider();
        var sut = new ConnectionLock(provider, _time, ShortWait);
        var otherReplica = await provider.AcquireAsync(ConnectionLock.LockName);

        (await AfterTheWaitAsync(SaveAsync(sut, Task.CompletedTask))).Should().Be("busy");

        await otherReplica.DisposeAsync();
        (await SaveAsync(sut, Task.CompletedTask)).Should().Be("saved");
    }

    /// <summary>The start of a brain review holds the lock and creates its job, which takes it too.</summary>
    [Fact]
    public async Task ACallInsideTheLock_RunsAtOnce_WhileOthersStayBusy()
    {
        var provider = new CountingProvider();
        var sut = new ConnectionLock(provider, _time, ShortWait);
        var (inside, release) = (new TaskCompletionSource<string>(), new TaskCompletionSource());

        var outer = sut.RunAsync(
            async () => { inside.SetResult(await SaveAsync(sut, Task.CompletedTask)); await release.Task; return "outer"; }, () => "busy", CancellationToken.None);

        (await inside.Task).Should().Be("saved");
        (await AfterTheWaitAsync(SaveAsync(sut, Task.CompletedTask))).Should().Be("busy", "the call inside must not have released the lock");
        release.SetResult();
        (await outer).Should().Be("outer");
        provider.Calls.Should().Be(1);
        (await SaveAsync(sut, Task.CompletedTask)).Should().Be("saved");
    }

    /// <summary>A task started inside the lock can outlive it; from then on it has to take the lock like everybody else.</summary>
    [Fact]
    public async Task ATaskThatOutlivesTheLock_NoLongerCountsAsItsHolder()
    {
        var sut = new ConnectionLock(new CountingProvider(), _time, ShortWait);
        var ended = new TaskCompletionSource();
        var inLine = new TaskCompletionSource();
        Task<string> late = null!;
        await sut.RunAsync(() =>
        {
            late = Task.Run(async () =>
            {
                await ended.Task;
                var save = SaveAsync(sut, Task.CompletedTask);
                inLine.SetResult();
                return await save;
            });
            return Task.FromResult("saved");
        }, () => "busy", CancellationToken.None);
        var release = new TaskCompletionSource();
        var next = SaveAsync(sut, release.Task);

        ended.SetResult();
        await inLine.Task;

        (await AfterTheWaitAsync(late)).Should().Be("busy");
        release.SetResult();
        await next;
    }

    [Fact]
    public async Task TheLock_IsReleasedAfterAnException()
    {
        var sut = new ConnectionLock(new CountingProvider(), _time, ShortWait);

        var failing = () => sut.RunAsync<string>(() => throw new InvalidOperationException("save failed"), () => "busy", CancellationToken.None);

        await failing.Should().ThrowAsync<InvalidOperationException>().WithMessage("save failed");
        (await SaveAsync(sut, Task.CompletedTask)).Should().Be("saved");
    }

    [Fact]
    public async Task ACancelledRequest_IsCancelled_NotBusy()
    {
        var sut = new ConnectionLock(new CountingProvider(), _time, TimeSpan.FromMinutes(5));
        var release = new TaskCompletionSource();
        var first = SaveAsync(sut, release.Task);
        using var cancelled = new CancellationTokenSource();
        var second = SaveAsync(sut, Task.CompletedTask, cancelled.Token);

        await cancelled.CancelAsync();

        await ((Func<Task>)(() => second)).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        await first;
    }

    /// <summary>A save that is itself cancelled must not be reported as a busy lock.</summary>
    [Fact]
    public async Task ACancellationInsideTheSave_AfterTheWait_StillThrows()
    {
        var sut = new ConnectionLock(new CountingProvider(), _time, ShortWait);

        var save = () => sut.RunAsync<string>(
            () => { _time.Advance(ShortWait * 3); throw new OperationCanceledException(); }, () => "busy", CancellationToken.None);

        await save.Should().ThrowAsync<OperationCanceledException>();
    }
}
