using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Connections;

/// <summary>Asks the provider of a connection whether its credentials work and what they may do.</summary>
public interface IConnectionChecker
{
    /// <summary>
    /// Checks <paramref name="connection"/>, which carries its real credentials. With <paramref name="mustProveAccess"/>
    /// (for a project admin) a connection without the rights its runs need fails. Without it (for the operator) only
    /// credentials that do not work fail, and missing rights are added to the message.
    /// </summary>
    Task<UiProviderCheck> CheckAsync(ProviderConfig connection, bool mustProveAccess, CancellationToken ct);
}
