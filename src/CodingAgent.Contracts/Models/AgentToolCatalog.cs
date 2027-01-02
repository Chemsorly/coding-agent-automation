using System.Diagnostics.CodeAnalysis;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// One agent CLI an agent profile can run, given by its job template's <c>providerType</c> (spec 053 D16).
/// </summary>
/// <param name="Id">The job template's <c>providerType</c>: <c>kiro</c>, <c>opencode</c> or <c>claude</c>.</param>
/// <param name="DisplayName">The tool's name in the UI.</param>
/// <param name="ProviderConfigType">The <see cref="ProviderConfig.ProviderType"/> of the agent config the agent receives.</param>
/// <param name="Efforts">The efforts the tool accepts besides <c>auto</c>; empty when the tool has no effort.</param>
/// <param name="Settings">The tool settings the Agent Profiles form shows (<see cref="ProviderSettingKeys"/>).</param>
/// <param name="DefaultMcpConfigPath">Where the agent writes the MCP servers when the profile sets no path.</param>
/// <param name="EffortsPerModel">
/// True when the efforts depend on the model and come from the tool's stored model list
/// (<see cref="AgentModelEntry.Efforts"/>) instead of <paramref name="Efforts"/>: OpenCode's per-model variants.
/// </param>
public sealed record AgentTool(
    string Id,
    string DisplayName,
    string ProviderConfigType,
    IReadOnlyList<string> Efforts,
    IReadOnlyList<string> Settings,
    string DefaultMcpConfigPath,
    bool EffortsPerModel = false);

/// <summary>
/// What each agent tool accepts and needs. Replaces the per-tool checks of the former agent provider page.
/// </summary>
public static class AgentToolCatalog
{
    /// <summary>The model or effort value that leaves the choice to the tool.</summary>
    public const string Auto = "auto";

    /// <summary>
    /// True when <paramref name="value"/> is null, blank, or <see cref="Auto"/>, ignoring surrounding whitespace and case.
    /// </summary>
    public static bool IsAutoOrBlank([NotNullWhen(false)] string? value) =>
        string.IsNullOrWhiteSpace(value)
        || string.Equals(value.Trim(), Auto, StringComparison.OrdinalIgnoreCase);

    public static readonly AgentTool Kiro = new(
        JobTemplateProviderType.Kiro,
        "Kiro",
        ProviderTypes.KiroCli,
        // kiro-cli has no xhigh; it would run it at high (KiroCliAgentProvider.ToKiroEffort), so it is not offered.
        Efforts: ["low", "medium", "high", "max"],
        Settings: [ProviderSettingKeys.AgentName],
        DefaultMcpConfigPath: "/home/ubuntu/.kiro/settings/mcp.json");

    public static readonly AgentTool OpenCode = new(
        JobTemplateProviderType.Opencode,
        "OpenCode",
        ProviderTypes.OpenCode,
        // OpenCode's effort is a per-model "variant" (DeepSeek: low/high/max reasoningEffort overlays); the model list
        // names each model's variants. Spec 053 req 2.5 (no effort) is reversed, see docs/internals/decisions.md.
        Efforts: [],
        Settings: [ProviderSettingKeys.BaseUrl],
        DefaultMcpConfigPath: AgentDefaults.OpenCodeConfigPath,
        EffortsPerModel: true);

    public static readonly AgentTool ClaudeCode = new(
        JobTemplateProviderType.Claude,
        "Claude Code",
        ProviderTypes.ClaudeCode,
        Efforts: ["low", "medium", "high", "xhigh", "max"],
        Settings: [ProviderSettingKeys.AuthMode],
        DefaultMcpConfigPath: AgentDefaults.ClaudeMcpConfigPath);

    public static IReadOnlyList<AgentTool> All { get; } = [Kiro, OpenCode, ClaudeCode];

    /// <summary>
    /// The tool a job template's <c>providerType</c> names, or null when it is empty or unknown. The ConfigMap renders
    /// an unset <c>providerType</c> as an empty string. The provider config type (<c>KiroCli</c>, …) is accepted too,
    /// as <see cref="JobTemplateProviderType.MatchesProviderConfigType"/> does. Case-insensitive.
    /// </summary>
    public static AgentTool? Find(string? providerType)
    {
        if (string.IsNullOrWhiteSpace(providerType))
            return null;
        var value = providerType.Trim();
        return All.FirstOrDefault(t =>
            t.Id.Equals(value, StringComparison.OrdinalIgnoreCase)
            || t.ProviderConfigType.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The longest effort name a route accepts.</summary>
    public const int MaxEffortLength = 40;

    /// <summary>
    /// True when <paramref name="effort"/> is <c>auto</c> or an effort <paramref name="tool"/> accepts. A tool with
    /// <see cref="AgentTool.EffortsPerModel"/> accepts any <see cref="IsEffortName">effort name</see>: which ones a
    /// model has depends on the model and on the stored list, which a route can outlive (a Custom model, an older
    /// list, an imported bundle). The pickers offer only the listed ones.
    /// </summary>
    public static bool AcceptsEffort(AgentTool tool, string? effort)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return string.Equals(effort, Auto, StringComparison.Ordinal)
            || tool.Efforts.Contains(effort ?? "", StringComparer.Ordinal)
            || (tool.EffortsPerModel && IsEffortName(effort));
    }

    /// <summary>
    /// True for a name a tool may define as an effort: 1–<see cref="MaxEffortLength"/> letters, digits, <c>.</c>,
    /// <c>_</c> and <c>-</c>, starting with a letter or digit. Also what reaches the pod's environment.
    /// </summary>
    public static bool IsEffortName(string? effort)
    {
        return !string.IsNullOrEmpty(effort)
            && effort.Length <= MaxEffortLength
            && char.IsAsciiLetterOrDigit(effort[0])
            && effort.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    /// <summary>
    /// The efforts a picker offers for <paramref name="model"/> on <paramref name="tool"/>, <c>auto</c> first: the
    /// tool's fixed efforts, or for <see cref="AgentTool.EffortsPerModel"/> the efforts of the model's entry in
    /// <paramref name="list"/> (only <c>auto</c> when the model is not listed).
    /// </summary>
    public static IReadOnlyList<string> EffortsFor(AgentTool tool, AgentModelList? list, string? model)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!tool.EffortsPerModel)
            return [Auto, .. tool.Efforts];
        var entry = list?.Entries.FirstOrDefault(e => string.Equals(e.Name, model?.Trim(), StringComparison.Ordinal));
        return [Auto, .. entry?.Efforts ?? []];
    }

    /// <summary>Every effort value any tool accepts, <c>auto</c> first. Used where the tool is not known.</summary>
    public static IReadOnlyList<string> AllEfforts { get; } = [Auto, "low", "medium", "high", "xhigh", "max"];
}
