using CodingAgent.Api.Consolidation;
using CodingAgent.Api.Dispatch;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 051 2.4b: the Consolidation page. Consolidation works across projects (a brain can serve
/// several), so reading needs global read and triggering needs global operator, except a refactoring
/// scan of one template, which an operator of the template's project may start (decisions.md,
/// consolidation scheduling). The page lists runs through <c>/api/ui/runs</c> and cancels a queued one
/// through <c>/api/ui/work-items/{id}/cancel</c>.
/// </summary>
internal static class UiConsolidationEndpoints
{
    public static RouteGroupBuilder MapUiConsolidationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/consolidation", GetOverview).RequireAuthorization(UiPolicies.GlobalRead);
        group.MapGet("/consolidation/auto-counters", GetAutoCounters).RequireAuthorization(UiPolicies.GlobalRead);
        group.MapGet("/consolidation/templates/{templateId}/refactoring-scan", GetRefactoringScanSettings).RequireAuthorization(UiPolicies.GlobalRead);
        group.MapPost("/consolidation/runs", Trigger).RequireAuthorization(UiPolicies.AnyOperator);
        return group;
    }

    /// <summary>GET /api/ui/consolidation — the template cards and the harness suggestions.</summary>
    internal static async Task<IResult> GetOverview(ConsolidationPageService page, CancellationToken ct) =>
        TypedResults.Ok(await page.GetOverviewAsync(ct));

    /// <summary>GET /api/ui/consolidation/auto-counters — automatic-start counters for each template and for harness suggestions.</summary>
    internal static async Task<IResult> GetAutoCounters(ConsolidationPageService page, CancellationToken ct) =>
        TypedResults.Ok(await page.GetAutoCountersAsync(ct));

    /// <summary>GET /api/ui/consolidation/templates/{templateId}/refactoring-scan — the settings a scan of the template runs with.</summary>
    internal static async Task<IResult> GetRefactoringScanSettings(string templateId, ConsolidationPageService page, CancellationToken ct) =>
        TypedResults.Ok(await page.GetRefactoringScanSettingsAsync(templateId, ct));

    /// <summary>POST /api/ui/consolidation/runs — 200 carries the message to show; a refusal answers 409 with the reason.</summary>
    internal static async Task<IResult> Trigger(
        UiConsolidationTriggerRequest request, IUserAccess access, IProjectStore projects, ConsolidationPageService page, CancellationToken ct)
    {
        var projectId = await RefactoringScanProjectIdAsync(request, projects, ct);
        if (projectId is null)
        {
            if (!access.CanOperate(null))
                throw new UiAccessDeniedException(StatusCodes.Status403Forbidden);
        }
        else
        {
            access.DemandOperate(projectId);
        }

        try
        {
            return TypedResults.Ok(await page.TriggerAsync(request, ct));
        }
        catch (DispatchRefusedException ex)
        {
            return TypedResults.Json(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// The project whose operators may start this run: the project that owns the template of a refactoring scan.
    /// Null for a brain consolidation, a request without a template, or a template of no project; those need a global operator.
    /// </summary>
    private static async Task<string?> RefactoringScanProjectIdAsync(
        UiConsolidationTriggerRequest request, IProjectStore projects, CancellationToken ct)
    {
        if (request.Type != ConsolidationRunType.RefactoringDetection || string.IsNullOrEmpty(request.TemplateId))
            return null;
        return (await projects.LoadProjectsAsync(ct)).FirstOrDefault(p => p.TemplateIds.Contains(request.TemplateId))?.Id;
    }
}
