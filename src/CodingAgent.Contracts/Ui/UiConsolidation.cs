using CodingAgent.Pipeline.Models;

namespace CodingAgent.Contracts.Ui;

/// <summary>
/// The Consolidation page (<c>GET /api/ui/consolidation</c>, global read). The API decides what each
/// template supports, so no stored template, project or setting leaves it.
/// </summary>
/// <param name="Templates">The enabled templates of enabled projects, by project name: one refactoring scan row each.</param>
/// <param name="Brains">The brains those templates use, by name: one brain row each.</param>
public sealed record UiConsolidationOverview(
    IReadOnlyList<UiConsolidationTemplate> Templates,
    IReadOnlyList<UiConsolidationBrain> Brains);

/// <summary>A pipeline whose repository can be scanned for refactorings.</summary>
public sealed record UiConsolidationTemplate(
    string Id, string Name, string ProjectId, string ProjectName, bool SupportsRefactoringDetection);

/// <summary>A brain and the templates that use it.</summary>
/// <param name="TemplateIds">The enabled templates that use the brain; each is in <see cref="UiConsolidationOverview.Templates"/>.</param>
/// <param name="ReviewTemplateId">The template a review starts from; null when the brain is read-only for all of them.</param>
public sealed record UiConsolidationBrain(
    string Id, string Name, IReadOnlyList<string> TemplateIds, string? ReviewTemplateId);

/// <summary>
/// What a refactoring scan of a template will run with
/// (<c>GET /api/ui/consolidation/templates/{templateId}/refactoring-scan</c>): the global settings with
/// the template's project overrides, and which values the project overrides.
/// </summary>
public sealed record UiRefactoringScanSettings(
    int MaxProposals,
    bool MaxProposalsIsProjectOverride,
    int HotspotLookbackDays,
    bool ReviewEnabled,
    bool ReviewEnabledIsProjectOverride);

/// <summary>
/// Body of <c>POST /api/ui/consolidation/runs</c>. <paramref name="TemplateId"/> identifies the template;
/// <paramref name="AutoDispatch"/> labels a refactoring scan's issues
/// <c>agent:next</c>; <paramref name="RefactoringFocus"/> selects which detection agent runs.
/// </summary>
public sealed record UiConsolidationTriggerRequest(ConsolidationRunType Type, string? TemplateId, bool AutoDispatch, RefactoringScanFocus RefactoringFocus = RefactoringScanFocus.All);

/// <summary>
/// Automatic-start counters for the Consolidation page (<c>GET /api/ui/consolidation/auto-counters</c>).
/// Only counters for types whose threshold is above zero are included; a missing key means the threshold
/// is zero or the counter failed to load (in which case the page omits it).
/// </summary>
/// <param name="BrainCounters">Keyed by brain id.</param>
/// <param name="RefactoringCounters">Keyed by template id.</param>
public sealed record UiConsolidationAutoCounters(
    IReadOnlyDictionary<string, UiAutoCounter> BrainCounters,
    IReadOnlyDictionary<string, UiAutoCounter> RefactoringCounters);

/// <summary>One automatic-start counter with current value, threshold, and optional blocked reason.</summary>
/// <param name="Blocked">
/// Non-null when the next automatic run is suppressed:
/// "auto paused: the last run failed" or "auto waiting: N scan issues still open".
/// </param>
public sealed record UiAutoCounter(int Count, int Threshold, string? Blocked);
