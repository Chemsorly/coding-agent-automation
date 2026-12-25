using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>A hub invocation recorded by <see cref="RecordingHubConnection"/>.</summary>
internal sealed record HubInvocation(string MethodName, object?[] Args);

/// <summary>
/// <see cref="HubConnection"/> test double that never opens a transport. The <c>InvokeAsync</c> extension
/// methods end in <c>InvokeCoreAsync</c> (and <c>SendAsync</c> in <c>SendCoreAsync</c>), which this class overrides
/// to record the call and complete it
/// (or fail it with <see cref="InvokeException"/>), so tests can observe hub calls such as
/// <c>RegisterAgent</c> and <c>DeregisterAgent</c> without a server.
/// </summary>
internal sealed class RecordingHubConnection : HubConnection
{
    private readonly List<HubInvocation> _invocations = [];
    private readonly List<(string MethodName, int Count, TaskCompletionSource Reached)> _waiters = [];

    public RecordingHubConnection()
        : base(
            Mock.Of<IConnectionFactory>(),
            new JsonHubProtocol(),
            new UriEndPoint(new Uri("http://localhost:9999/hubs/agent")),
            // TODO: BuildServiceProvider() returns an IDisposable that is never disposed. Benign with one
            // instance per test, but consider storing the provider and disposing it, or using a NullServiceProvider
            // if the base constructor accepts one.
            new ServiceCollection().BuildServiceProvider(),
            NullLoggerFactory.Instance)
    {
    }

    /// <summary>When set, every invocation fails with this exception.</summary>
    public Exception? InvokeException { get; set; }

    /// <summary>What every successful invocation returns.</summary>
    public object? InvokeResult { get; set; }

    /// <summary>Runs on every invocation, after it is recorded, so a test can change state mid-sequence.</summary>
    public Action? OnInvoke { get; set; }

    /// <summary>
    /// Per-call exception queue. When non-empty, each invocation dequeues and throws the next
    /// entry (null = succeed). Falls back to <see cref="InvokeException"/> once the queue is drained.
    /// Use this to script "throw once, succeed thereafter" scenarios.
    /// </summary>
    public Queue<Exception?> InvokeExceptionQueue { get; } = new();

    /// <summary>Snapshot of the invocations recorded so far, in call order.</summary>
    public IReadOnlyList<HubInvocation> Invocations
    {
        get
        {
            lock (_invocations)
                return _invocations.ToList();
        }
    }

    /// <summary>Completes once <paramref name="methodName"/> has been invoked <paramref name="count"/> times.</summary>
    public Task WaitForInvocationsAsync(string methodName, int count)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_invocations)
        {
            _waiters.Add((methodName, count, reached));
            CompleteWaiters();
        }
        return reached.Task;
    }

    private void CompleteWaiters()
    {
        foreach (var waiter in _waiters.Where(w => _invocations.Count(i => i.MethodName == w.MethodName) >= w.Count))
            waiter.Reached.TrySetResult();
    }

    public override Task<object?> InvokeCoreAsync(
        string methodName, Type returnType, object?[] args, CancellationToken cancellationToken = default)
    {
        Exception? ex;
        lock (_invocations)
        {
            _invocations.Add(new HubInvocation(methodName, args));
            CompleteWaiters();
            // Drain queue first; fall back to InvokeException when queue is empty
            ex = InvokeExceptionQueue.Count > 0
                ? InvokeExceptionQueue.Dequeue()
                : InvokeException;
        }

        OnInvoke?.Invoke();

        return ex is null
            ? Task.FromResult(InvokeResult)
            : Task.FromException<object?>(ex);
    }

    public override Task SendCoreAsync(string methodName, object?[] args, CancellationToken cancellationToken = default) =>
        InvokeCoreAsync(methodName, typeof(object), args, cancellationToken);
}
