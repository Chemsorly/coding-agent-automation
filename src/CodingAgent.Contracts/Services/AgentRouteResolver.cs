using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Why a route was refused: the closed set of the <c>reason</c> tag of <c>pipeline.routing.refusals</c> and of the
/// <c>RefusalReason</c> log property (spec 053 req 9.10, 9.13).
/// </summary>
public static class AgentRouteRefusalReason
{
    /// <summary>No row at any level.</summary>
    public const string NoRoute = "no_route";

    /// <summary>The route names a profile that does not exist.</summary>
    public const string ProfileUnavailable = "profile_unavailable";

    /// <summary>The profile's job template has no known tool.</summary>
    public const string NoTool = "no_tool";

    /// <summary>The profile's job template is not the one the work item was queued for.</summary>
    public const string TemplateChanged = "template_changed";

    /// <summary>The built agent config's Id is used by another config of the assignment.</summary>
    public const string ConfigCollision = "config_collision";

    /// <summary>No person approved the issue as it is now (<see cref="IssueAcceptance"/>).</summary>
    public const string IssueNotAccepted = "issue_not_accepted";

    public static IReadOnlyList<string> All { get; } =
        [NoRoute, ProfileUnavailable, NoTool, TemplateChanged, ConfigCollision, IssueNotAccepted];

    /// <summary>The text shown and logged when no route resolves (req 2.9).</summary>
    public const string NoRouteText = "No agent route: set the default route in Settings → Agents → Routing";

    /// <summary>
    /// The work item payload property that holds the reason code of a refused claim. A refused item is Failed with
    /// <c>InfrastructureFailure</c> (req 4.5, no new enum value), the class a late Running report recovers; the code tells
    /// the recovery that no retry changes this failure.
    /// </summary>
    public const string PayloadProperty = "routeRefusal";
}

/// <summary>
/// The outcome of <see cref="AgentRouteResolver.Resolve"/>: a route snapshot and its profile, or a refusal with the
/// reason code (<see cref="AgentRouteRefusalReason"/>) and the text to show.
/// </summary>
public sealed record AgentRouteResult
{
    private AgentRouteResult(AgentRouteSnapshot? snapshot, AgentProfile? profile, string? reason, string? text)
    {
        Snapshot = snapshot;
        Profile = profile;
        RefusalReason = reason;
        RefusalText = text;
    }

    public AgentRouteSnapshot? Snapshot { get; }

    /// <summary>The routed profile; null for a refusal.</summary>
    public AgentProfile? Profile { get; }

    /// <summary>One of <see cref="AgentRouteRefusalReason"/>; null when routed.</summary>
    public string? RefusalReason { get; }

    /// <summary>The text shown on the refusing surface; null when routed.</summary>
    public string? RefusalText { get; }

    /// <summary>Spec 061 DD4: the row's fallback, resolved like a main route; null when the row has none, fallback routes are off, or it does not resolve.</summary>
    public AgentRouteSnapshot? Fallback { get; init; }

    /// <summary>The profile of <see cref="Fallback"/>; null when there is none.</summary>
    public AgentProfile? FallbackProfile { get; init; }

    /// <summary>Why the row's fallback cannot be used (for the caller to log); null when it resolved or there is none.</summary>
    public string? FallbackProblem { get; init; }

    public bool IsRefused => Snapshot is null;

    public static AgentRouteResult Routed(AgentRouteSnapshot snapshot, AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        return new(snapshot, profile, null, null);
    }

    public static AgentRouteResult Refused(string reason, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return new(null, null, reason, text);
    }
}

/// <summary>
/// Spec 053 req 4.1: the route of a work item is the repository row for its task type, else the global row for its
/// task type, else the global default. The first row found is used; a row that does not resolve is refused and does
/// not fall through to the next level, and nothing picks a profile no row names (D15). A rework without a row of its
/// own at a level takes that level's Implementation row. Pure.
/// </summary>
public static class AgentRouteResolver
{
    /// <summary>
    /// Resolves the route of <paramref name="taskType"/> work for <paramref name="template"/>. Spec 061 DD4: the found
    /// row's fallback is resolved the same way and returned in Fallback / FallbackProfile; one that does not resolve is
    /// reported in FallbackProblem and never refuses the main route.
    /// </summary>
    /// <param name="taskType">The work item's task type.</param>
    /// <param name="template">The template that owns the work item's repository; null applies the global rows only.</param>
    /// <param name="routing">The global routing table.</param>
    /// <param name="profiles">All agent profiles.</param>
    /// <param name="toolsByKey">
    /// Job template key → <c>providerType</c> (<c>JobTemplateStore.ToolsByKey</c>). Empty means no job templates are
    /// known (a host without templates): the template checks are skipped and the snapshot's tool is empty. A missing
    /// job template is not refused here; the dispatcher defers such work and alerts.
    /// </param>
    public static AgentRouteResult Resolve(
        WorkItemTaskType taskType,
        PipelineJobTemplate? template,
        AgentRouting routing,
        IReadOnlyList<AgentProfile> profiles,
        IReadOnlyDictionary<string, string> toolsByKey)
    {
        ArgumentNullException.ThrowIfNull(routing);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(toolsByKey);

        if (!TryFindRow(taskType, template, routing, out var row, out var source))
            return AgentRouteResult.Refused(AgentRouteRefusalReason.NoRoute, AgentRouteRefusalReason.NoRouteText);

        // Spec 061 req 1.2: switches that are off hide the light fields and the fallback; stored values stay.
        row = AgentRouteSwitches.Effective(row, routing);

        var profile = profiles.FirstOrDefault(p => string.Equals(p.Id, row.ProfileId, StringComparison.Ordinal));
        if (profile is null)
        {
            return AgentRouteResult.Refused(
                AgentRouteRefusalReason.ProfileUnavailable,
                $"The {SourceText(source)} route for {AgentRouteLabels.TaskType(taskType)} names agent profile " +
                $"'{row.ProfileId}', which does not exist");
        }

        if (!TryFindTool(profile, toolsByKey, out var tool))
            return AgentRouteResult.Refused(AgentRouteRefusalReason.NoTool, NoToolText(profile.JobTemplateKey(), profile));

        var (fallbackSnapshot, fallbackProfile, problem) = ResolveFallback(taskType, row, source, profiles, toolsByKey);
        var snapshot = new AgentRouteSnapshot(profile.Id, profile.DisplayName, tool, row.Model, row.Effort, source, row.LightModel, row.LightEffort);
        if (fallbackSnapshot is not null && fallbackProfile is not null && InRunFallbackRule.IsPossible(profile, fallbackProfile, tool))
            snapshot = snapshot with { InRunFallback = fallbackSnapshot };

        return AgentRouteResult.Routed(snapshot, profile) with
        {
            Fallback = fallbackSnapshot,
            FallbackProfile = fallbackProfile,
            FallbackProblem = problem,
        };
    }

    private static (AgentRouteSnapshot? Snapshot, AgentProfile? Profile, string? Problem) ResolveFallback(
        WorkItemTaskType taskType, AgentRoute row, AgentRouteSource source,
        IReadOnlyList<AgentProfile> profiles, IReadOnlyDictionary<string, string> toolsByKey)
    {
        if (row.Fallback is not { } fallback)
            return (null, null, null);

        var fallbackProfile = profiles.FirstOrDefault(p => string.Equals(p.Id, fallback.ProfileId, StringComparison.Ordinal));
        if (fallbackProfile is null)
        {
            return (null, null,
                $"The {SourceText(source)} route for {AgentRouteLabels.TaskType(taskType)} names fallback agent profile '{fallback.ProfileId}', which does not exist");
        }

        if (!TryFindTool(fallbackProfile, toolsByKey, out var fallbackTool))
            return (null, null, NoToolText(fallbackProfile.JobTemplateKey(), fallbackProfile));

        return (new AgentRouteSnapshot(fallbackProfile.Id, fallbackProfile.DisplayName, fallbackTool, fallback.Model, fallback.Effort, source, fallback.LightModel, fallback.LightEffort),
            fallbackProfile, null);
    }

    /// <summary>
    /// The tool id of <paramref name="profile"/>'s job template: "" when no job templates are known or the template is
    /// not among them; false when the template is known but its providerType is not a known tool.
    /// </summary>
    private static bool TryFindTool(AgentProfile profile, IReadOnlyDictionary<string, string> toolsByKey, out string tool)
    {
        tool = "";
        if (toolsByKey.Count == 0 || !toolsByKey.TryGetValue(profile.JobTemplateKey(), out var providerType))
            return true;
        var known = AgentToolCatalog.Find(providerType);
        if (known is null)
            return false;
        tool = known.Id;
        return true;
    }

    /// <summary>The refusal text for a job template without a known tool (design "Route Resolution").</summary>
    public static string NoToolText(string jobTemplateKey, AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return $"Job template {jobTemplateKey} of agent profile '{profile.DisplayName}' has no providerType";
    }

    private static bool TryFindRow(
        WorkItemTaskType taskType,
        PipelineJobTemplate? template,
        AgentRouting routing,
        out AgentRoute row,
        out AgentRouteSource source)
    {
        if (FindTaskRow(template?.AgentRoutes, taskType) is { } repositoryRow)
        {
            (row, source) = (repositoryRow, AgentRouteSource.Repository);
            return true;
        }

        if (FindTaskRow(routing.ByTaskType, taskType) is { } globalRow)
        {
            (row, source) = (globalRow, AgentRouteSource.GlobalTaskRow);
            return true;
        }

        if (routing.Default is { } defaultRow)
        {
            (row, source) = (defaultRow, AgentRouteSource.GlobalDefault);
            return true;
        }

        (row, source) = (null!, default);
        return false;
    }

    /// <summary>The row for the task type. A rework writes code: without a row of its own it uses the Implementation row.</summary>
    private static AgentRoute? FindTaskRow(IReadOnlyDictionary<WorkItemTaskType, AgentRoute>? rows, WorkItemTaskType taskType)
    {
        // Tables read from JSON can be null or carry null rows; a null row is no row.
        if (rows is null)
            return null;
        if (rows.TryGetValue(taskType, out var row) && row is not null)
            return row;
        return taskType == WorkItemTaskType.Rework ? rows.GetValueOrDefault(WorkItemTaskType.Implementation) : null;
    }

    private static string SourceText(AgentRouteSource source) => source switch
    {
        AgentRouteSource.Repository => "repository",
        AgentRouteSource.GlobalTaskRow => "global",
        _ => "global default",
    };
}
