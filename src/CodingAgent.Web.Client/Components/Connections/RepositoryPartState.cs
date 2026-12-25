using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Connections;

public enum RepositoryPartMode { SameAsRepository, Another, None }

/// <summary>One connection part of the "Add repository" form while it is filled in.</summary>
/// <param name="ExistingId">The chosen stored connection; empty for a new one.</param>
/// <param name="Draft">The values of a new connection. They stay while another choice is tried.</param>
public sealed record RepositoryPartState(RepositoryPartMode Mode, string ExistingId, ConnectionDraft Draft)
{
    public static RepositoryPartState New(RepositoryPartMode mode, ProviderKind kind) =>
        new(mode, "", ConnectionDraft.New(ConnectionProviderTypes.All.First(t => t.Kinds.Contains(kind)), kind));

    public bool IsNewConnection => Mode == RepositoryPartMode.Another && ExistingId.Length == 0;

    /// <summary>The part as the API takes it; null for none.</summary>
    public UiConnectionPart? ToRequest(ProviderKind kind) => Mode switch
    {
        RepositoryPartMode.None => null,
        RepositoryPartMode.SameAsRepository => new UiConnectionPart(null, SameAsRepository: true, null),
        _ when ExistingId.Length > 0 => new UiConnectionPart(ExistingId, SameAsRepository: false, null),
        _ => new UiConnectionPart(null, SameAsRepository: false, Draft.ToConfig(kind, RepositoryRole.Work, "")),
    };
}
