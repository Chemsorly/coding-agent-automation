using System.Text;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>A route's model that is not on its tool's stored list (spec 058 req 4.2, 8.3).</summary>
/// <param name="Row">The row label: <c>Default</c>, a task type name, with <c> (light)</c> for the light model.</param>
/// <param name="Tool">The tool id of the row's profile. <c>Tool</c> is the list key or tool id the row was checked against.</param>
/// <param name="Model">The model the row names.</param>
public sealed record UnlistedModel(string Row, string Tool, string Model);

/// <summary>
/// Spec 058 DD2: the pure rules of the per-tool model lists. The agent and the API apply <see cref="Normalize"/> to a
/// tool's answer; the web pages and the API's save log use the rest. A list that never updated
/// (<see cref="AgentModelList.UpdatedAt"/> null) counts as no list.
/// </summary>
public static class AgentModelLists
{
    private const string Ellipsis = "…";

    /// <summary>
    /// Req 1.2: the entries of a tool's answer, in the order reported. Names are trimmed; blank names, <c>auto</c>,
    /// <c>default</c>, names <see cref="AgentRouteValidator.ValidateModel"/> refuses and ordinal duplicates are dropped.
    /// Labels lose control characters and are cut to <see cref="AgentModelList.MaxLabelLength"/>. Efforts keep only
    /// <see cref="AgentToolCatalog.IsEffortName">effort names</see> other than <c>auto</c>. At most
    /// <see cref="AgentModelList.MaxEntries"/> entries and <see cref="AgentModelList.MaxTotalUtf8Bytes"/> bytes of names,
    /// labels and efforts are kept; <paramref name="dropped"/> counts every reported model not kept.
    /// </summary>
    public static IReadOnlyList<AgentModelEntry> Normalize(IEnumerable<AgentModelInfo> reported, out int dropped)
    {
        ArgumentNullException.ThrowIfNull(reported);
        var entries = new List<AgentModelEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bytes = 0;
        var full = false;
        dropped = 0;
        foreach (var info in reported)
        {
            var name = info?.ModelId?.Trim() ?? "";
            if (full || !IsEntryName(name) || seen.Contains(name))
            {
                dropped++;
                continue;
            }

            var label = CleanLabel(info!.Description);
            var efforts = CleanEfforts(info.Efforts);
            var size = Encoding.UTF8.GetByteCount(name) + (label is null ? 0 : Encoding.UTF8.GetByteCount(label))
                + (efforts?.Sum(Encoding.UTF8.GetByteCount) ?? 0);
            if (entries.Count >= AgentModelList.MaxEntries || bytes + size > AgentModelList.MaxTotalUtf8Bytes)
            {
                full = true;
                dropped++;
                continue;
            }

            seen.Add(name);
            bytes += size;
            entries.Add(new AgentModelEntry(name, label, efforts));
        }

        return entries;
    }

    /// <summary>True when <paramref name="list"/> holds the result of a successful update.</summary>
    public static bool HasList(AgentModelList? list) => list?.UpdatedAt is not null;

    /// <summary>
    /// Req 4.1, D6: true when <paramref name="model"/> is blank, <c>auto</c>, or an entry of <paramref name="list"/>
    /// (ordinal), and when there is no list.
    /// </summary>
    public static bool IsListed(AgentModelList? list, string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || IsAuto(model) || !HasList(list))
            return true;
        return list!.Entries.Any(e => string.Equals(e.Name, model, StringComparison.Ordinal));
    }

    /// <summary>
    /// Req 4.3: the part after the first <c>/</c> when there is one, lower-cased, letters and digits only
    /// (<c>claude-sonnet-4-6</c>, <c>claude-sonnet-4.6</c> and <c>anthropic/claude-sonnet-4-6</c> give
    /// <c>claudesonnet46</c>).
    /// </summary>
    public static string ComparisonKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var slash = name.IndexOf('/', StringComparison.Ordinal);
        var rest = slash >= 0 ? name[(slash + 1)..] : name;
        return string.Concat(rest.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant));
    }

    /// <summary>
    /// Req 4.3, D7: the one entry of <paramref name="target"/> whose <see cref="ComparisonKey"/> equals
    /// <paramref name="model"/>'s; null for no list, a blank or <c>auto</c> model, and zero or several matches.
    /// </summary>
    public static string? CarryOver(string? model, AgentModelList? target)
    {
        if (string.IsNullOrWhiteSpace(model) || IsAuto(model) || !HasList(target))
            return null;
        var key = ComparisonKey(model);
        if (key.Length == 0)
            return null;
        var matches = target!.Entries.Where(e => ComparisonKey(e.Name) == key).Take(2).ToList();
        return matches.Count == 1 ? matches[0].Name : null;
    }

    /// <summary>
    /// Req 4.2, 4.5: the models and light models of the global table, fallbacks included, that are not on the list of
    /// their profile's tool. <paramref name="toolOfProfile"/> gives a profile id's tool id (null when unknown). A tool
    /// without a list adds nothing. Spec 061: <paramref name="toolOfProfile"/> gives a profile id's model list key; a tool id still works and
    /// means that tool's default list.
    /// </summary>
    public static IReadOnlyList<UnlistedModel> Unlisted(
        AgentRouting routing, Func<string, string?> toolOfProfile, IReadOnlyList<AgentModelList> lists)
    {
        ArgumentNullException.ThrowIfNull(routing);
        var result = new List<UnlistedModel>();
        if (routing.Default is not null)
            AddUnlisted(result, AgentRouteLabels.DefaultRow, routing.Default, toolOfProfile, lists);
        result.AddRange(Unlisted(routing.ByTaskType, toolOfProfile, lists));
        return result;
    }

    /// <summary>
    /// Req 4.2: <see cref="Unlisted(AgentRouting, Func{string, string?}, IReadOnlyList{AgentModelList})"/> for a
    /// repository's rows, in the order the routing tables list task types. Spec 061: <paramref name="toolOfProfile"/> gives a profile id's model list key; a tool id still works and
    /// means that tool's default list.
    /// </summary>
    public static IReadOnlyList<UnlistedModel> Unlisted(
        IReadOnlyDictionary<WorkItemTaskType, AgentRoute>? rows,
        Func<string, string?> toolOfProfile,
        IReadOnlyList<AgentModelList> lists)
    {
        ArgumentNullException.ThrowIfNull(toolOfProfile);
        ArgumentNullException.ThrowIfNull(lists);
        var result = new List<UnlistedModel>();
        if (rows is null)
            return result;
        foreach (var (taskType, route) in rows.OrderBy(r => Order(r.Key)).ThenBy(r => (int)r.Key))
            AddUnlisted(result, AgentRouteLabels.TaskType(taskType), route, toolOfProfile, lists);
        return result;
    }

    /// <summary>
    /// Spec 061 req 6.1: the model list a credential reads. OpenCode keeps one list for all its backends
    /// ("opencode:commandcode" → "opencode"); every other credential has its own list.
    /// </summary>
    public static string ListKeyOf(string credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        return credential == AgentCredentials.Opencode
               || credential.StartsWith(AgentCredentials.OpencodeBackendPrefix, StringComparison.Ordinal)
            ? AgentCredentials.Opencode
            : credential;
    }

    /// <summary>
    /// Spec 061 req 6.3: the list a tool's lists were before spec 061: kiro → "kiro", opencode → "opencode", Claude Code →
    /// "claude-subscription". Null for an unknown tool. Accepts what AgentToolCatalog.Find accepts.
    /// </summary>
    public static string? ListKeyOfTool(string? tool)
    {
        var known = AgentToolCatalog.Find(tool);
        if (ReferenceEquals(known, AgentToolCatalog.Kiro))
            return AgentCredentials.Kiro;
        if (ReferenceEquals(known, AgentToolCatalog.OpenCode))
            return AgentCredentials.Opencode;
        if (ReferenceEquals(known, AgentToolCatalog.ClaudeCode))
            return AgentCredentials.ClaudeSubscription;
        return null;
    }

    /// <summary>Spec 061 req 6.1: the tool id of a list key: both Claude list keys → "claude"; otherwise the tool the key names, or null.</summary>
    public static string? ToolOfListKey(string listKey) =>
        listKey is AgentCredentials.ClaudeSubscription or AgentCredentials.ClaudeApiKey
            ? JobTemplateProviderType.Claude
            : AgentToolCatalog.Find(listKey)?.Id;

    /// <summary>Spec 061 req 6.1: the list key of a stored list; a list without Credential is its tool's default list.</summary>
    public static string ListKeyOfList(AgentModelList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return list.Credential ?? ListKeyOfTool(list.Tool) ?? list.Tool;
    }

    /// <summary>
    /// Spec 061 req 6.1: the list for <paramref name="key"/>: the list whose list key is the key; for a tool id ("claude")
    /// the tool's default list. Null for a null or blank key and when no list matches.
    /// </summary>
    public static AgentModelList? FindList(IReadOnlyList<AgentModelList> lists, string? key)
    {
        ArgumentNullException.ThrowIfNull(lists);
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var exact = lists.FirstOrDefault(l => string.Equals(ListKeyOfList(l), key, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;
        var fallback = ListKeyOfTool(key);
        return fallback is not null && !string.Equals(fallback, key, StringComparison.OrdinalIgnoreCase)
            ? lists.FirstOrDefault(l => string.Equals(ListKeyOfList(l), fallback, StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private static void AddUnlisted(
        List<UnlistedModel> result, string label, AgentRoute route, Func<string, string?> toolOfProfile,
        IReadOnlyList<AgentModelList> lists)
    {
        var tool = toolOfProfile(route.ProfileId);
        if (!string.IsNullOrEmpty(tool))
        {
            var list = FindList(lists, tool);
            if (!IsListed(list, route.Model))
                result.Add(new UnlistedModel(label, tool, route.Model));
            if (!IsListed(list, route.LightModel))
                result.Add(new UnlistedModel($"{label} (light)", tool, route.LightModel!));
        }
        if (route.Fallback is { } fallback)
            AddUnlisted(result, $"{label} (fallback)", fallback with { Fallback = null }, toolOfProfile, lists);
    }

    private static int Order(WorkItemTaskType taskType)
    {
        for (var i = 0; i < AgentRouteLabels.TaskTypes.Count; i++)
        {
            if (AgentRouteLabels.TaskTypes[i] == taskType)
                return i;
        }

        return int.MaxValue;
    }

    private static bool IsAuto(string model) => string.Equals(model.Trim(), AgentToolCatalog.Auto, StringComparison.OrdinalIgnoreCase);

    private static bool IsEntryName(string name) =>
        name.Length > 0
        && !IsAuto(name)
        && !string.Equals(name, "default", StringComparison.OrdinalIgnoreCase)
        && AgentRouteValidator.ValidateModel("", name).Count == 0;

    /// <summary>
    /// The reported efforts that are effort names other than <c>auto</c>, without duplicates, at most
    /// <see cref="AgentModelList.MaxEffortsPerEntry"/>; null when none is left.
    /// </summary>
    private static List<string>? CleanEfforts(IReadOnlyList<string>? efforts)
    {
        var kept = efforts?
            .Select(e => e?.Trim())
            .Where(e => AgentToolCatalog.IsEffortName(e) && !IsAuto(e!))
            .Select(e => e!)
            .Distinct(StringComparer.Ordinal)
            .Take(AgentModelList.MaxEffortsPerEntry)
            .ToList();
        return kept is { Count: > 0 } ? kept : null;
    }

    private static string? CleanLabel(string? description)
    {
        if (string.IsNullOrEmpty(description))
            return null;
        var label = new string(description.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (label.Length == 0)
            return null;
        return label.Length > AgentModelList.MaxLabelLength
            ? label[..(AgentModelList.MaxLabelLength - 1)] + Ellipsis
            : label;
    }
}
