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

    /// <summary>Spec 058 DD8: the stored model list of each credential list; a row's pickers offer the entries of its profile's list.</summary>
    [Parameter] public IReadOnlyList<AgentModelList> ModelLists { get; set; } = [];

    /// <summary>Spec 061 DD10: the pause text of every paused credential, from the routing page data.</summary>
    [Parameter] public IReadOnlyDictionary<string, string> PausedCredentials { get; set; } = new Dictionary<string, string>();

    /// <summary>Spec 061 req 1.2: shows the light fields; the Routing page passes its "Light models" switch.</summary>
    [Parameter] public bool ShowLight { get; set; } = true;

    /// <summary>Spec 061 req 5.2: shows a Fallback sub-row under each row that names a route.</summary>
    [Parameter] public bool ShowFallback { get; set; }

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

    /// <summary>
    /// Spec 061 req 2.1: the credential a route on <paramref name="profile"/> with <paramref name="model"/> is billed to:
    /// the profile's base credential, and for OpenCode the backend named by the model (opencode:commandcode).
    /// </summary>
    public static string? CredentialOf(UiRoutingProfile? profile, string? model)
    {
        if (profile is null)
            return null;
        var baseCredential = profile.BaseCredential ?? AgentCredentials.For(profile.Tool, null);
        return string.Equals(baseCredential, AgentCredentials.Opencode, StringComparison.Ordinal)
            ? AgentCredentials.For(profile.Tool, null, model) ?? baseCredential
            : baseCredential;
    }

    /// <summary>Spec 061 req 6.1, DD11: the key of the model list a route on <paramref name="profile"/> picks from.</summary>
    public static string? ListKeyFor(UiRoutingProfile? profile, string? model) =>
        CredentialOf(profile, model) is { } credential ? AgentModelLists.ListKeyOf(credential) : null;

    /// <summary>Spec 056 req 4.6, spec 061 req 2.2: the pause text of the first paused credential of a row (its model, then its light model).</summary>
    private string? PausedTextOf(string? profileId, string model, string lightModel)
    {
        var profile = ProfileOf(profileId);
        var main = model.Length > 0 ? model : AgentToolCatalog.Auto;
        foreach (var m in new[] { main, ShowLight ? lightModel : "" }.Where(m => m.Length > 0))
        {
            if (CredentialOf(profile, m) is { } credential && PausedCredentials.TryGetValue(credential, out var text))
                return text;
        }
        return null;
    }

    private string? ListKeyOf(string? profileId) => ListKeyFor(ProfileOf(profileId), null);

    private AgentModelList? ListOf(string? listKey) => listKey is null ? null : AgentModelLists.FindList(ModelLists, listKey);

    private IEnumerable<(string ProfileId, string Model)> NamedModels()
    {
        var inherited = Inherited is null
            ? []
            : new[] { Inherited.Default }.Concat(Inherited.ByTaskType?.Values ?? []).OfType<AgentRoute>();
        foreach (var row in Rows.Where(r => r.UseRoute))
        {
            yield return (row.ProfileId, row.Model);
            yield return (row.ProfileId, row.LightModel);
            if (row.FallbackProfileId.Length > 0)
            {
                yield return (row.FallbackProfileId, row.FallbackModel);
                yield return (row.FallbackProfileId, row.FallbackLightModel);
            }
        }
        foreach (var route in inherited)
        {
            yield return (route.ProfileId, route.Model);
            yield return (route.ProfileId, route.LightModel ?? "");
            if (route.Fallback is { } fallback)
            {
                yield return (fallback.ProfileId, fallback.Model);
                yield return (fallback.ProfileId, fallback.LightModel ?? "");
            }
        }
    }

    /// <summary>
    /// Req 3.1, 3.3: the models the pickers offer besides <c>auto</c>: the profile's stored list, or, when it has none,
    /// the models the rows and the inherited table already name for profiles with the same list key (no labels).
    /// </summary>
    private IReadOnlyList<AgentModelEntry> EntriesFor(string? profileId)
    {
        var listKey = ListKeyOf(profileId);
        if (ListOf(listKey) is { } list && AgentModelLists.HasList(list))
            return list.Entries;

        return NamedModels()
            .Where(m => string.Equals(ListKeyOf(m.ProfileId), listKey, StringComparison.Ordinal))
            .Select(m => m.Model.Trim())
            .Where(m => m.Length > 0 && !string.Equals(m, AgentToolCatalog.Auto, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Select(m => new AgentModelEntry(m, null))
            .ToList();
    }

    /// <summary>Req 4.1: the mark of a model that is not on its profile's stored list; null when listed or there is no list.</summary>
    private string? UnlistedText(string? profileId, string? model)
    {
        var listKey = ListKeyOf(profileId);
        var list = ListOf(listKey);
        if (listKey is null || AgentModelLists.IsListed(list, model?.Trim()))
            return null;
        var updated = list!.UpdatedAt!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return $"Not on {AgentCredentials.DisplayName(listKey)}'s model list (updated {updated})";
    }

    /// <summary>Req 3.3: the list keys a row uses that have no stored list yet.</summary>
    private IEnumerable<string> ListKeysWithoutAList() =>
        Rows.Where(r => r.UseRoute)
            .Select(r => ListKeyOf(r.ProfileId))
            .Concat(Rows.Where(r => r.UseRoute && ShowFallback && r.FallbackProfileId.Length > 0).Select(r => ListKeyOf(r.FallbackProfileId)))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Where(k => !AgentModelLists.HasList(ListOf(k)));

    private string NoListText(string listKey) => Repository
        ? $"No model list for {AgentCredentials.DisplayName(listKey)} yet — update it"
        : $"No model list for {AgentCredentials.DisplayName(listKey)} yet — update it under Model lists";

    /// <summary>
    /// Spec 061 D14, S8: a profile change carries a model over to the new list when one entry matches (spec 058 req
    /// 4.3), resets it when the new list exists and does not name it, and keeps it without a list. Then the efforts
    /// the new tool does not take are reset.
    /// </summary>
    private void OnProfileChanged(RouteRow row, string? profileId)
    {
        var oldProfileId = row.ProfileId;
        var oldTool = ToolOf(row.ProfileId);
        row.ProfileId = profileId ?? "";
        var newTool = ToolOf(row.ProfileId);
        var toolChanged = newTool is not null && newTool.Id != oldTool?.Id;
        var (model, lightModel) = ModelsAfterProfileChange(oldProfileId, row.ProfileId, row.Model, row.LightModel);
        row.Model = model;
        if (ShowLight)
            row.LightModel = lightModel;
        ResetEfforts(row, toolChanged);
    }

    /// <summary>Spec 061 req 5.2: a changed or removed fallback profile keeps its hidden light fields unless None is chosen.</summary>
    private void OnFallbackProfileChanged(RouteRow row, string? profileId)
    {
        if (string.IsNullOrEmpty(profileId))
        {
            row.FallbackProfileId = "";
            row.FallbackModel = AgentToolCatalog.Auto;
            row.FallbackEffort = AgentToolCatalog.Auto;
            row.FallbackLightModel = "";
            row.FallbackLightEffort = "";
            return;
        }
        var oldProfileId = row.FallbackProfileId;
        var oldTool = ToolOf(row.FallbackProfileId);
        row.FallbackProfileId = profileId;
        var newTool = ToolOf(row.FallbackProfileId);
        var toolChanged = newTool is not null && newTool.Id != oldTool?.Id;
        var (model, lightModel) = ModelsAfterProfileChange(oldProfileId, row.FallbackProfileId, row.FallbackModel, row.FallbackLightModel);
        row.FallbackModel = model;
        if (ShowLight)
            row.FallbackLightModel = lightModel;
        ResetFallbackEfforts(row, toolChanged);
    }

    /// <summary>
    /// Spec 061 D14, review S8: a model after its row's profile changed to another list: the one entry that matches it
    /// (spec 058 req 4.3), else <paramref name="reset"/> when the new list exists and does not name it; without a list
    /// the model stays.
    /// </summary>
    private static string ModelForNewList(string model, AgentModelList? list, string reset)
    {
        if (AgentModelLists.CarryOver(model, list) is { } carried)
            return carried;
        return AgentModelLists.HasList(list) && !AgentModelLists.IsListed(list, model.Trim()) ? reset : model;
    }

    /// <summary>Spec 061 D14: the model and light model a row keeps when its profile changes; only a change of list key resets.</summary>
    private (string Model, string LightModel) ModelsAfterProfileChange(string oldProfileId, string newProfileId, string model, string lightModel)
    {
        var newListKey = ListKeyOf(newProfileId);
        if (newListKey is null || string.Equals(newListKey, ListKeyOf(oldProfileId), StringComparison.Ordinal))
            return (model, lightModel);
        var list = ListOf(newListKey);
        return (ModelForNewList(model, list, AgentToolCatalog.Auto), lightModel.Length > 0 ? ModelForNewList(lightModel, list, "") : lightModel);
    }

    /// <summary>Req 4.2: the save confirmation, e.g. "1 model is not on their tool's list: Default: x (Claude Code). Save anyway?".</summary>
    public static string ConfirmText(IReadOnlyList<UnlistedModel> unlisted)
    {
        ArgumentNullException.ThrowIfNull(unlisted);
        var rows = string.Join(", ", unlisted.Select(u => $"{u.Row}: {u.Model} ({AgentToolCatalog.Find(u.Tool)?.DisplayName ?? AgentCredentials.DisplayName(u.Tool)})"));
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
    /// Req 4.2, DD8: the models and light models of <paramref name="rows"/> that are not on their profile's stored list,
    /// for the save confirmation.
    /// </summary>
    public static IReadOnlyList<UnlistedModel> Unlisted(
        IEnumerable<RouteRow> rows, IReadOnlyList<UiRoutingProfile> profiles, IReadOnlyList<AgentModelList> lists)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var byId = profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        return AgentModelLists.Unlisted(RouteRow.ToRouting(rows), id => ListKeyFor(byId.GetValueOrDefault(id), null), lists);
    }

    /// <summary>
    /// The efforts the effort picker offers for <paramref name="model"/>, <c>auto</c> first: the tool's, or for OpenCode
    /// the variants of the model's list entry. A <paramref name="current"/> effort that is not among them is kept as an
    /// extra option, so a saved table always renders (a Custom model, an older list).
    /// </summary>
    private IReadOnlyList<string> EffortsFor(AgentTool? tool, string? profileId, string? model, string current)
    {
        var efforts = tool is null ? AgentToolCatalog.AllEfforts : AgentToolCatalog.EffortsFor(tool, ListOf(ListKeyOf(profileId)), model);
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
    private (string Effort, string LightEffort) KeptEfforts(
        string profileId, bool toolChanged, string model, string effort, string lightModel, string lightEffort)
    {
        if (ToolOf(profileId) is not { } tool)
            return (effort, lightEffort);
        var list = ListOf(ListKeyOf(profileId));
        var perModel = tool.EffortsPerModel && (toolChanged || AgentModelLists.HasList(list));
        bool Takes(string m, string e) => perModel
            ? AgentToolCatalog.EffortsFor(tool, list, m).Contains(e, StringComparer.Ordinal)
            : AgentToolCatalog.AcceptsEffort(tool, e);

        if (!Takes(model, effort))
            effort = AgentToolCatalog.Auto;
        if (lightEffort.Length > 0 && !Takes(lightModel.Length > 0 ? lightModel : model, lightEffort))
            lightEffort = "";
        return (effort, lightEffort);
    }

    private void ResetEfforts(RouteRow row, bool toolChanged)
    {
        var (effort, lightEffort) = KeptEfforts(row.ProfileId, toolChanged, row.Model, row.Effort, row.LightModel, row.LightEffort);
        row.Effort = effort;
        if (ShowLight)
            row.LightEffort = lightEffort;
    }

    private void ResetFallbackEfforts(RouteRow row, bool toolChanged)
    {
        if (row.FallbackProfileId.Length == 0)
            return;
        var (effort, lightEffort) = KeptEfforts(row.FallbackProfileId, toolChanged, row.FallbackModel, row.FallbackEffort, row.FallbackLightModel, row.FallbackLightEffort);
        row.FallbackEffort = effort;
        if (ShowLight)
            row.FallbackLightEffort = lightEffort;
    }

    /// <summary>After a model change: an OpenCode variant the new model does not name is reset.</summary>
    private void AfterModelChanged(RouteRow row) => ResetEfforts(row, toolChanged: false);

    private void AfterFallbackModelChanged(RouteRow row) => ResetFallbackEfforts(row, toolChanged: false);

    private void SetRoute(RouteRow row)
    {
        var inherited = InheritedRoute(row).Route;
        var fallback = inherited?.Fallback;
        row.UseRoute = true;
        row.ProfileId = inherited?.ProfileId ?? "";
        row.Model = inherited?.Model ?? AgentToolCatalog.Auto;
        row.Effort = inherited?.Effort ?? AgentToolCatalog.Auto;
        row.LightModel = inherited?.LightModel ?? "";
        row.LightEffort = inherited?.LightEffort ?? "";
        row.FallbackProfileId = fallback?.ProfileId ?? "";
        row.FallbackModel = fallback?.Model ?? AgentToolCatalog.Auto;
        row.FallbackEffort = fallback?.Effort ?? AgentToolCatalog.Auto;
        row.FallbackLightModel = fallback?.LightModel ?? "";
        row.FallbackLightEffort = fallback?.LightEffort ?? "";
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
            row.FallbackProfileId = source.FallbackProfileId;
            row.FallbackModel = source.FallbackModel;
            row.FallbackEffort = source.FallbackEffort;
            row.FallbackLightModel = source.FallbackLightModel;
            row.FallbackLightEffort = source.FallbackLightEffort;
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

    public string FallbackProfileId { get; set; } = "";

    public string FallbackModel { get; set; } = AgentToolCatalog.Auto;

    public string FallbackEffort { get; set; } = AgentToolCatalog.Auto;

    public string FallbackLightModel { get; set; } = "";

    public string FallbackLightEffort { get; set; } = "";

    public AgentRoute ToRoute() => new(ProfileId, Model.Trim(), Effort, BlankToNull(LightModel), BlankToNull(LightEffort), FallbackRoute());

    private AgentRoute? FallbackRoute() => FallbackProfileId.Length == 0
        ? null
        : new(FallbackProfileId, FallbackModel.Trim(), FallbackEffort, BlankToNull(FallbackLightModel), BlankToNull(FallbackLightEffort));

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
        FallbackProfileId = route?.Fallback?.ProfileId ?? "",
        FallbackModel = route?.Fallback?.Model ?? AgentToolCatalog.Auto,
        FallbackEffort = route?.Fallback?.Effort ?? AgentToolCatalog.Auto,
        FallbackLightModel = route?.Fallback?.LightModel ?? "",
        FallbackLightEffort = route?.Fallback?.LightEffort ?? "",
    };
}
