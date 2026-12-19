namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Spec 058 DD2: one model a tool accepts as a route's model, with an optional label (a description, or for a Claude
/// alias the full id it resolves to).
/// </summary>
/// <param name="Name">The model as a route names it.</param>
/// <param name="Label">A description, or null.</param>
/// <param name="Efforts">
/// The efforts the model accepts besides <c>auto</c>, for a tool whose efforts depend on the model
/// (<see cref="AgentTool.EffortsPerModel"/>: OpenCode's variants); null when the tool did not name any.
/// </param>
public sealed record AgentModelEntry(string Name, string? Label, IReadOnlyList<string>? Efforts = null);

/// <summary>
/// Spec 058 D1, D11, req 1.1: the stored model list of one agent tool, from its latest update. A failed update keeps
/// <see cref="Entries"/> and <see cref="UpdatedAt"/> and sets <see cref="LastError"/>; a list that never updated has no
/// entries and a null <see cref="UpdatedAt"/>.
/// </summary>
/// <param name="Tool">The tool id (<see cref="JobTemplateProviderType"/>): <c>kiro</c>, <c>claude</c>, <c>opencode</c>.</param>
/// <param name="Entries">The models in the order the tool reported them.</param>
/// <param name="UpdatedAt">When the last successful update stored <see cref="Entries"/>; null when none did.</param>
/// <param name="JobName">The model-fetch Job of the last successful update.</param>
/// <param name="LastError">The error of the last failed update; null when none failed.</param>
/// <param name="LastErrorAt">When the last update failed.</param>
/// <param name="Credential">Spec 061 DD11: the list key this list belongs to (AgentModelLists.ListKeyOf): kiro, claude-subscription, claude-api-key or opencode; null in a list stored before spec 061, which Tool names.</param>
public sealed record AgentModelList(
    string Tool,
    IReadOnlyList<AgentModelEntry> Entries,
    DateTimeOffset? UpdatedAt,
    string? JobName,
    string? LastError,
    DateTimeOffset? LastErrorAt,
    string? Credential = null)
{
    /// <summary>Key prefix of the lists in the key-value store; one key per tool.</summary>
    public const string KeyPrefix = "agent-models:";

    /// <summary>Req 1.2: at most this many entries per list.</summary>
    public const int MaxEntries = 300;

    /// <summary>Req 1.2: a label is cut to this many characters.</summary>
    public const int MaxLabelLength = 120;

    /// <summary>At most this many efforts are kept per entry.</summary>
    public const int MaxEffortsPerEntry = 16;

    /// <summary>Req 1.2, DV2: names and labels together stay below the agent hub's 128 KB message limit.</summary>
    public const int MaxTotalUtf8Bytes = 100 * 1024;

    /// <summary>The key-value store key of <paramref name="tool"/>'s list.</summary>
    public static string KeyOf(string tool) => KeyPrefix + tool;
}
