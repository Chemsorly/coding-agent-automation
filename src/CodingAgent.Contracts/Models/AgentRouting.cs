using System.Text.Json.Serialization;
using MessagePack;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Which agent profile runs a task type, with which model and effort (spec 053). <see cref="Model"/> is always set;
/// <c>auto</c> lets the tool choose. <see cref="Effort"/> <c>auto</c> is the tool's default. The optional light tier
/// (<see cref="LightModel"/>, <see cref="LightEffort"/>) is what stages that need little judgement run with; a blank
/// value is unset and means the route's own. <see cref="Fallback"/> is the optional route used while this route's
/// credential is paused (spec 061); a fallback never has its own fallback.
/// </summary>
[MessagePackObject]
public sealed record AgentRoute(
    [property: Key(0)] string ProfileId,
    [property: Key(1)] string Model,
    [property: Key(2)] string Effort,
    [property: Key(3)] string? LightModel = null,
    [property: Key(4)] string? LightEffort = null,
    [property: Key(5)] AgentRoute? Fallback = null);

/// <summary>
/// The global routing table: the default route plus one optional route per task type. Stored as one JSON entry
/// (key <see cref="StorageKey"/>) apart from the pipeline configuration; only the Routing endpoints write it.
/// </summary>
public sealed record AgentRouting
{
    /// <summary>Key of the routing table in the key-value store.</summary>
    public const string StorageKey = "agent-routing";

    /// <summary>The route of every task type without its own row. Required once any agent profile exists.</summary>
    public AgentRoute? Default { get; init; }

    /// <summary>Routes that replace <see cref="Default"/> for one task type.</summary>
    public IReadOnlyDictionary<WorkItemTaskType, AgentRoute> ByTaskType { get; init; } = new Dictionary<WorkItemTaskType, AgentRoute>();

    /// <summary>Spec 061 req 1.2: false hides the light fields of every row and dispatch ignores them; stored values stay.</summary>
    public bool LightEnabled { get; init; }

    /// <summary>Spec 061 req 1.2: false hides the fallback of every row and dispatch ignores it; stored values stay.</summary>
    public bool FallbackEnabled { get; init; }

    /// <summary>An empty table: no default route and no task rows. Every work item is refused until a default is set.</summary>
    public static AgentRouting Empty { get; } = new();
}

/// <summary>Where a resolved route came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentRouteSource>))]
public enum AgentRouteSource
{
    /// <summary>The repository's own row for the task type (on its pipeline job template).</summary>
    Repository,

    /// <summary>The global row for the task type.</summary>
    GlobalTaskRow,

    /// <summary>The global default route.</summary>
    GlobalDefault,

    /// <summary>
    /// A work item created before spec 053, routed when an agent claimed it. Never produced since spec 056; kept because
    /// stored payloads carry the name.
    /// </summary>
    [Obsolete("Never produced since spec 056; kept because stored payloads carry the name.")] // NOSONAR S1133 — kept for backward-compatible stored payloads
    Claim,

    /// <summary>
    /// A work item a previous-release API stored without a selector, routed by the dispatcher. Never produced since
    /// spec 056; kept because stored payloads carry the name.
    /// </summary>
    [Obsolete("Never produced since spec 056; kept because stored payloads carry the name.")] // NOSONAR S1133 — kept for backward-compatible stored payloads
    Dispatch,
}

/// <summary>
/// The route a work item is pinned to when it is created. <see cref="Tool"/> is the job template's tool at creation
/// and is used for telemetry only; the claim reads the tool from the job template again.
/// <see cref="IsFallback"/>: the item runs on its row's fallback; <see cref="FallbackReason"/>: the pause reason (or
/// failure category) of the main credential; <see cref="InRunFallback"/>: the row's fallback when it can take over
/// inside the pod (same job template); <see cref="SwitchedAtStep"/> / <see cref="SwitchedAt"/>: the run phase and time
/// of an in-run switch; <see cref="FallbackFrom"/>: the main route's credential that was paused or refused, so the Run
/// page can name it (spec 061).
/// </summary>
public sealed record AgentRouteSnapshot(
    string ProfileId,
    string ProfileName,
    string Tool,
    string Model,
    string Effort,
    AgentRouteSource Source,
    string? LightModel = null,
    string? LightEffort = null,
    bool IsFallback = false,
    string? FallbackReason = null,
    AgentRouteSnapshot? InRunFallback = null,
    string? SwitchedAtStep = null,
    DateTimeOffset? SwitchedAt = null,
    string? FallbackFrom = null);

/// <summary>Display texts for routing, shared by refusal texts, validation messages and log lines.</summary>
public static class AgentRouteLabels
{
    /// <summary>The name of the default row.</summary>
    public const string DefaultRow = "Default";

    /// <summary>The task types in the order the routing tables list them (req 2.1).</summary>
    public static IReadOnlyList<WorkItemTaskType> TaskTypes { get; } =
    [
        WorkItemTaskType.Implementation,
        WorkItemTaskType.Review,
        WorkItemTaskType.Decomposition,
        WorkItemTaskType.Triage,
        WorkItemTaskType.Consolidation,
    ];

    /// <summary>The name a task type has on the Routing page.</summary>
    public static string TaskType(WorkItemTaskType taskType) => taskType switch
    {
        WorkItemTaskType.Implementation => "Implementation",
        WorkItemTaskType.Review => "PR review",
        WorkItemTaskType.Decomposition => "Decomposition",
        WorkItemTaskType.Triage => "Triage",
        WorkItemTaskType.Consolidation => "Consolidation",
        WorkItemTaskType.Rework => "PR rework",
        _ => ((int)taskType).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>How a route source is named in texts and in the <c>RouteSource</c> log property.</summary>
    public static string Source(AgentRouteSource source) => source switch
    {
        AgentRouteSource.Repository => "repository",
        AgentRouteSource.GlobalTaskRow => "global task row",
        AgentRouteSource.GlobalDefault => "global default",
        AgentRouteSource.Claim => "routed at claim (earlier release)",
        AgentRouteSource.Dispatch => "routed at dispatch (earlier release)",
        _ => "unknown",
    };
}
