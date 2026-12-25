using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// The hub connection a running job calls, looked up again on every call. The connection manager replaces a
/// connection it cannot keep and disposes the old one, so a job that held on to the instance could no longer
/// reach the orchestrator.
/// </summary>
public sealed class HubConnectionSource
{
    private readonly Func<HubConnection> _current;

    public HubConnectionSource(Func<HubConnection> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        _current = current;
    }

    /// <summary>The connection to use now. Read it for each call and do not keep it.</summary>
    public HubConnection Current => _current();

    /// <summary>A source for a connection that is never replaced.</summary>
    public static implicit operator HubConnectionSource(HubConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return new HubConnectionSource(() => connection);
    }
}
