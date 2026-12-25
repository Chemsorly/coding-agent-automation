using CodingAgent.Api.Consolidation;
using CodingAgent.Api.Dispatch;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 051 2.4b: the Consolidation page. Consolidation works across projects (a brain can serve
/// several), so reading needs global read and triggering needs global operator, except a refactoring
/// scan of one template, which an operator of the template's project may start, and the review of a brain that the
/// template's project owns, which an admin of that project may start (decisions.md, consolidation scheduling). The page
/// lists runs through <c>/api/ui/runs</c> and cancels a queued one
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
        UiConsolidationTriggerRequest request, IUserAccess access, IConfigurationStore store, ConsolidationPageService page,
        ConnectionLock connectionLock, CancellationToken ct)
    {
        var projectId = await RefactoringScanProjectIdAsync(request, store, ct);
        if (projectId is not null)
            access.DemandOperate(projectId);
        else if (!access.CanOperate(null))
        {
            // Under the lock, so that the template cannot get another brain between this check and the start.
            return await connectionLock.RunAsync(async () => await IsReviewOfOwnBrainAsync(request, access, store, ct)
                ? await StartAsync(request, page, ct)
                : throw new UiAccessDeniedException(StatusCodes.Status403Forbidden), ct);
        }
        return await StartAsync(request, page, ct);
    }

    private static async Task<IResult> StartAsync(UiConsolidationTriggerRequest request, ConsolidationPageService page, CancellationToken ct)
    {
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
    /// Whether the user is admin of the template's project and that project owns the brain (spec 062 D15). A review can
    /// change every line of a brain, so an operator of the project is not enough; a global brain belongs to everybody.
    /// </summary>
    private static async Task<bool> IsReviewOfOwnBrainAsync(
        UiConsolidationTriggerRequest request, IUserAccess access, IConfigurationStore store, CancellationToken ct)
    {
        if (request.Type != ConsolidationRunType.BrainConsolidation || string.IsNullOrEmpty(request.TemplateId))
            return false;
        var state = await ConnectionState.LoadAsync(store, ct);
        var brainId = state.Templates.FirstOrDefault(t => t.Id == request.TemplateId)?.BrainProviderId;
        return brainId is not null && state.ProjectOf(request.TemplateId) is { } project
            && access.Grant.RoleFor(project.Id) >= AccessRole.Admin
            && ConnectionUseRules.IsOwnedBy(state.Connections.GetValueOrDefault(brainId), project.Id);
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
