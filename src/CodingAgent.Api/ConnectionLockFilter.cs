using CodingAgent.Infrastructure.Locking;

namespace CodingAgent.Api;

/// <summary>
/// Runs a handler while holding the <see cref="ConnectionLock"/>. The whole handler, because the UI handlers read the
/// stored row and merge into it before they save. The body is read before the filter runs, so a slow client does not
/// hold the lock.
/// </summary>
internal sealed class ConnectionLockFilter(ConnectionLock connectionLock) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        await connectionLock.RunAsync(
            async () => await next(context), () => ConnectionLockExtensions.Busy(), context.HttpContext.RequestAborted);
}

/// <summary>Marks a route whose filter takes the lock: ASP.NET Core leaves no trace of a filter on the endpoint.</summary>
internal sealed class ConnectionLockMarker;

internal static class ConnectionLockExtensions
{
    /// <summary>Every route that changes connections, their owner, or what names them takes the lock through this.</summary>
    public static RouteHandlerBuilder RequireConnectionLock(this RouteHandlerBuilder route) =>
        route.AddEndpointFilter<ConnectionLockFilter>().WithMetadata(new ConnectionLockMarker());

    /// <summary>For the handlers that ask GitHub or GitLab first, and take the lock only to save.</summary>
    public static Task<IResult> RunAsync(this ConnectionLock connectionLock, Func<Task<IResult>> save, CancellationToken ct) =>
        connectionLock.RunAsync(save, Busy, ct);

    internal static IResult Busy() => TypedResults.Conflict(ConnectionLock.BusyText);
}
