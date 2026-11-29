using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.Components.Shared;

/// <summary>
/// Spec 053: the routing editor of the Routing page and of the repository page. A row names a route (profile, model,
/// effort) or uses what it inherits. On the Routing page (six rows) a task row without a route uses the Default row; on
/// the repository page (<see cref="Inherited"/> set, five rows whatever the template's switches say, req 3.7) a row
/// inherits the global table's route. The API validates the rows when they are saved.
/// </summary>
public partial class RouteTable
{
    /// <summary>The rows to edit; the table changes them in place.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<RouteRow> Rows { get; set; } = [];

    /// <summary>The profiles a route can name (spec 056: every profile; a paused credential is shown, not hidden).</summary>
    [Parameter, EditorRequired] public IReadOnlyList<UiRoutingProfile> Profiles { get; set; } = [];

    /// <summary>The global routing table the rows inherit; set on the repository page.</summary>
    [Parameter] public AgentRouting? Inherited { get; set; }

    /// <summary>Spec 058 DD8: the stored model list of each tool; a row's pickers offer its tool's entries.</summary>
    [Parameter] public IReadOnlyList<AgentModelList> ModelLists { get; set; } = [];

    private bool Repository => Inherited is not null;

    private string InheritLabel => Repository ? "Inherit" : "Use default";

    private static string RowKey(RouteRow row) => row.TaskType?.ToString().ToLowerInvariant() ?? "default";

    private static string RowLabel(RouteRow row) =>
        row.TaskType is { } taskType ? AgentRouteLabels.TaskType(taskType) : AgentRouteLabels.DefaultRow;

    private UiRoutingProfile? ProfileOf(string? profileId) =>
        Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));

    private AgentTool? ToolOf(string? profileId) => AgentToolCatalog.Find(ProfileOf(profileId)?.Tool);

    private static string ProfileLabel(UiRoutingProfile profile)
    {
        var tool = AgentToolCatalog.Find(profile.Tool)?.DisplayName ?? "no tool";
        return $"{profile.Name} ({tool})";
    }

    /// <summary>Spec 056 req 4.6: the pause text of the row's profile's credential; null when it is available.</summary>
    private string? PausedTextOf(string? profileId) => ProfileOf(profileId)?.PausedText;

    private AgentModelList? ListOf(AgentTool? tool) =>
        tool is null ? null : ModelLists.FirstOrDefault(l => string.Equals(l.Tool, tool.Id, StringComparison.Ordinal));

    /// <summary>
    /// Req 3.1, 3.3: the models the pickers offer besides <c>auto</c>: the tool's stored list, or, when it has none,
    /// the models the rows and the inherited table already name for profiles of the tool (no labels).
    /// </summary>
    private IReadOnlyList<AgentModelEntry> EntriesFor(AgentTool? tool)
    {
        if (tool is null)
            return [];
        if (ListOf(tool) is { } list && AgentModelLists.HasList(list))
            return list.Entries;

        var inherited = Inherited is null
            ? []
            : new[] { Inherited.Default }.Concat(Inherited.ByTaskType?.Values ?? []).OfType<AgentRoute>();
        return Rows.Where(r => r.UseRoute).Select(r => (r.ProfileId, r.Model, r.LightModel))
            .Concat(inherited.Select(r => (r.ProfileId, r.Model, LightModel: r.LightModel ?? "")))
            .Where(r => ToolOf(r.ProfileId)?.Id == tool.Id)
            .SelectMany(r => new[] { r.Model, r.LightModel })
            .Select(m => m.Trim())
            .Where(m => m.Length > 0 && !string.Equals(m, AgentToolCatalog.Auto, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Select(m => new AgentModelEntry(m, null))
            .ToList();
    }

    /// <summary>Req 4.1: the mark of a model that is not on its tool's stored list; null when listed or there is no list.</summary>
    private string? UnlistedText(AgentTool? tool, string? model)
    {
        var list = ListOf(tool);
        if (tool is null || AgentModelLists.IsListed(list, model?.Trim()))
            return null;
        var updated = list!.UpdatedAt!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return $"Not on {tool.DisplayName}'s model list (updated {updated})";
    }

    /// <summary>Req 3.3: the tools a row uses that have no stored list yet.</summary>
    private IEnumerable<AgentTool> ToolsWithoutAList() =>
        Rows.Where(r => r.UseRoute)
            .Select(r => ToolOf(r.ProfileId))
            .OfType<AgentTool>()
            .Distinct()
            .Where(t => !AgentModelLists.HasList(ListOf(t)));

    private string NoListText(AgentTool tool) => Repository
        ? $"No model list for {tool.DisplayName} yet — update it"
        : $"No model list for {tool.DisplayName} yet — update it under Model lists";

    /// <summary>
    /// Req 4.3, D7: a profile of another tool carries the model and light model over to that tool's spelling when its
    /// list has exactly one match; otherwise they stay (and are marked). Then the efforts the new tool does not take
    /// are reset.
    /// </summary>
    private void OnProfileChanged(RouteRow row, string? profileId)
    {
        var oldTool = ToolOf(row.ProfileId);
        row.ProfileId = profileId ?? "";
        var newTool = ToolOf(row.ProfileId);
        var toolChanged = newTool is not null && newTool.Id != oldTool?.Id;
        if (toolChanged)
        {
            var list = ListOf(newTool);
            row.Model = AgentModelLists.CarryOver(row.Model, list) ?? row.Model;
            if (row.LightModel.Length > 0)
                row.LightModel = AgentModelLists.CarryOver(row.LightModel, list) ?? row.LightModel;
        }

        ResetEfforts(row, toolChanged);
    }

    /// <summary>Req 4.2: the save confirmation, e.g. "1 model is not on their tool's list: Default: x (Claude Code). Save anyway?".</summary>
    public static string ConfirmText(IReadOnlyList<UnlistedModel> unlisted)
    {
        ArgumentNullException.ThrowIfNull(unlisted);
        var rows = string.Join(", ", unlisted.Select(u => $"{u.Row}: {u.Model} ({AgentToolCatalog.Find(u.Tool)?.DisplayName ?? u.Tool})"));
        var subject = unlisted.Count == 1 ? "1 model is" : $"{unlisted.Count} models are";
        return $"{subject} not on their tool's list: {rows}. Save anyway?";
    }

    /// <summary>
    /// Req 4.2: what a save still has to ask about. Null when the table may be saved: no unlisted model, or exactly
    /// the ones the user <paramref name="confirmed"/>. Otherwise the current unlisted models, to ask about again
    /// (a row edited after the confirmation appeared is never saved unasked).
    /// </summary>
    public static IReadOnlyList<UnlistedModel>? StillToConfirm(
        IReadOnlyList<UnlistedModel> current, IReadOnlyList<UnlistedModel>? confirmed)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (current.Count == 0 || (confirmed is not null && current.SequenceEqual(confirmed)))
            return null;
        return current;
    }

    /// <summary>
    /// Req 4.2, DD8: the models and light models of <paramref name="rows"/> that are not on their tool's stored list,
    /// for the save confirmation.
    /// </summary>
    public static IReadOnlyList<UnlistedModel> Unlisted(
        IEnumerable<RouteRow> rows, IReadOnlyList<UiRoutingProfile> profiles, IReadOnlyList<AgentModelList> lists)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var toolByProfile = profiles.ToDictionary(p => p.Id, p => AgentToolCatalog.Find(p.Tool)?.Id, StringComparer.Ordinal);
        return AgentModelLists.Unlisted(RouteRow.ToRouting(rows), id => toolByProfile.GetValueOrDefault(id), lists);
    }

    /// <summary>
    /// The efforts the effort picker offers for <paramref name="model"/>, <c>auto</c> first: the tool's, or for OpenCode
    /// the variants of the model's list entry. A <paramref name="current"/> effort that is not among them is kept as an
    /// extra option, so a saved table always renders (a Custom model, an older list).
    /// </summary>
    private IReadOnlyList<string> EffortsFor(AgentTool? tool, string? model, string current)
    {
        var efforts = tool is null ? AgentToolCatalog.AllEfforts : AgentToolCatalog.EffortsFor(tool, ListOf(tool), model);
        return current.Length == 0 || efforts.Contains(current, StringComparer.Ordinal) ? efforts : [.. efforts, current];
    }

    /// <summary>The light effort picker's model: the light model, or the route's model when the row has none.</summary>
    private static string LightModelOf(RouteRow row) => row.LightModel.Length > 0 ? row.LightModel : row.Model;

    /// <summary>
    /// Resets an effort the row's tool would not take (to auto; the light effort to "same as above"): one the save
    /// would refuse, and for OpenCode a variant the model does not name. Without a list an OpenCode variant is only
    /// reset when the tool changed (<paramref name="toolChanged"/>), so a table edited before the first update keeps
    /// its variants.
    /// </summary>
    private void ResetEfforts(RouteRow row, bool toolChanged)
    {
        if (ToolOf(row.ProfileId) is not { } tool)
            return;
        var perModel = tool.EffortsPerModel && (toolChanged || AgentModelLists.HasList(ListOf(tool)));
        bool Takes(string model, string effort) => perModel
            ? AgentToolCatalog.EffortsFor(tool, ListOf(tool), model).Contains(effort, StringComparer.Ordinal)
            : AgentToolCatalog.AcceptsEffort(tool, effort);

        if (!Takes(row.Model, row.Effort))
            row.Effort = AgentToolCatalog.Auto;
        if (row.LightEffort.Length > 0 && !Takes(LightModelOf(row), row.LightEffort))
            row.LightEffort = "";
    }

    /// <summary>After a model change: an OpenCode variant the new model does not name is reset.</summary>
    private void AfterModelChanged(RouteRow row) => ResetEfforts(row, toolChanged: false);

    private void SetRoute(RouteRow row)
    {
        var inherited = InheritedRoute(row).Route;
        row.UseRoute = true;
        row.ProfileId = inherited?.ProfileId ?? "";
        row.Model = inherited?.Model ?? AgentToolCatalog.Auto;
        row.Effort = inherited?.Effort ?? AgentToolCatalog.Auto;
        row.LightModel = inherited?.LightModel ?? "";
        row.LightEffort = inherited?.LightEffort ?? "";
    }

    private static void Inherit(RouteRow row) => row.UseRoute = false;

    /// <summary>Req 3.2: puts this row's route on all five task rows.</summary>
    private void UseForAll(RouteRow source)
    {
        foreach (var row in Rows.Where(r => r.TaskType is not null))
        {
            row.UseRoute = true;
            row.ProfileId = source.ProfileId;
            row.Model = source.Model;
            row.Effort = source.Effort;
            row.LightModel = source.LightModel;
            row.LightEffort = source.LightEffort;
        }
    }

    /// <summary>What a row without a route uses, and where that comes from.</summary>
    private (AgentRoute? Route, string Source) InheritedRoute(RouteRow row)
    {
        if (!Repository)
        {
            var defaultRow = Rows.FirstOrDefault(r => r.TaskType is null);
            return defaultRow is { ProfileId.Length: > 0 }
                ? (defaultRow.ToRoute(), AgentRouteLabels.DefaultRow.ToLowerInvariant())
                : (null, "");
        }

        // A table read from JSON can carry null rows or no row dictionary; neither is a route.
        if (row.TaskType is { } taskType && Inherited!.ByTaskType?.TryGetValue(taskType, out var taskRow) == true && taskRow is not null)
            return (taskRow, AgentRouteLabels.Source(AgentRouteSource.GlobalTaskRow));
        return Inherited!.Default is { } globalDefault
            ? (globalDefault, AgentRouteLabels.Source(AgentRouteSource.GlobalDefault))
            : (null, "");
    }

    /// <summary>Req 3.2: profile · model · effort · job template key · source of what the row inherits.</summary>
    private string InheritText(RouteRow row)
    {
        var (route, source) = InheritedRoute(row);
        if (route is null)
            return AgentRouteRefusalReason.NoRouteText;
        var profile = ProfileOf(route.ProfileId);
        return string.Join(" · ",
            profile?.Name ?? route.ProfileId,
            RouteText.Model(route.Model),
            $"effort {route.Effort}",
            profile?.JobTemplateKey ?? "?",
            source);
    }
}

/// <summary>
/// One row of a <see cref="RouteTable"/>: the Default row (<see cref="TaskType"/> null, always a route) or a task row,
/// which names a route only when <see cref="UseRoute"/> is set.
/// </summary>
public sealed class RouteRow
{
    public WorkItemTaskType? TaskType { get; init; }

    public bool UseRoute { get; set; }

    public string ProfileId { get; set; } = "";

    public string Model { get; set; } = AgentToolCatalog.Auto;

    public string Effort { get; set; } = AgentToolCatalog.Auto;

    public string LightModel { get; set; } = "";

    public string LightEffort { get; set; } = "";

    public AgentRoute ToRoute() => new(ProfileId, Model.Trim(), Effort, BlankToNull(LightModel), BlankToNull(LightEffort));

    private static string? BlankToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The six rows of the global table: Default, then the task types in table order.</summary>
    public static List<RouteRow> ForRouting(AgentRouting routing)
    {
        ArgumentNullException.ThrowIfNull(routing);
        var rows = new List<RouteRow> { From(null, routing.Default, alwaysRoute: true) };
        rows.AddRange(AgentRouteLabels.TaskTypes.Select(t => From(t, routing.ByTaskType?.GetValueOrDefault(t), alwaysRoute: false)));
        return rows;
    }

    /// <summary>The global table of <paramref name="rows"/>. A Default row without a profile is no default route.</summary>
    public static AgentRouting ToRouting(IEnumerable<RouteRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var list = rows.ToList();
        var defaultRow = list.FirstOrDefault(r => r.TaskType is null);
        return new AgentRouting
        {
            Default = defaultRow is { ProfileId.Length: > 0 } ? defaultRow.ToRoute() : null,
            ByTaskType = ToRepositoryRoutes(list),
        };
    }

    /// <summary>The five task rows of a repository.</summary>
    public static List<RouteRow> ForRepository(IReadOnlyDictionary<WorkItemTaskType, AgentRoute>? routes) =>
        AgentRouteLabels.TaskTypes.Select(t => From(t, routes?.GetValueOrDefault(t), alwaysRoute: false)).ToList();

    /// <summary>The task rows of <paramref name="rows"/> that name a route.</summary>
    public static Dictionary<WorkItemTaskType, AgentRoute> ToRepositoryRoutes(IEnumerable<RouteRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows
            .Where(r => r is { TaskType: not null, UseRoute: true })
            .ToDictionary(r => r.TaskType!.Value, r => r.ToRoute());
    }

    private static RouteRow From(WorkItemTaskType? taskType, AgentRoute? route, bool alwaysRoute) => new()
    {
        TaskType = taskType,
        UseRoute = alwaysRoute || route is not null,
        ProfileId = route?.ProfileId ?? "",
        Model = route?.Model ?? AgentToolCatalog.Auto,
        Effort = route?.Effort ?? AgentToolCatalog.Auto,
        LightModel = route?.LightModel ?? "",
        LightEffort = route?.LightEffort ?? "",
    };
}
