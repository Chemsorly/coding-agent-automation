namespace CodingAgent.Contracts.Ui;

/// <summary>PUT /api/ui/settings/provider-configs/owner: the connections and their new owner project; null makes them global.</summary>
public sealed record UiConnectionOwnerRequest(IReadOnlyList<string> ConnectionIds, string? ProjectId);
