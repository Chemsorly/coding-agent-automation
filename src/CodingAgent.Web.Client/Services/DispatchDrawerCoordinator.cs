using System.Runtime.CompilerServices;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;

namespace CodingAgent.Web.Services;

/// <summary>
/// Shared drawer orchestration for the Pipelines page and the repository page: refreshing active
/// items before a drawer opens, paging, label filters, badge lookup, dispatch and the issue
/// drawer's dependency check.
/// </summary>
public sealed class DispatchDrawerCoordinator
{
    private readonly IIssueDrawerService _issueDrawerService;
    private readonly IPrReviewDrawerService _prReviewDrawerService;
    private readonly IEpicDrawerService _epicDrawerService;
    private readonly IAccessGuard _guard;

    public DispatchDrawerCoordinator(DispatchDrawers drawers, IAccessGuard guard)
    {
        ArgumentNullException.ThrowIfNull(drawers);
        ArgumentNullException.ThrowIfNull(guard);
        _issueDrawerService = drawers.Issue;
        _prReviewDrawerService = drawers.PrReview;
        _epicDrawerService = drawers.Epic;
        _guard = guard;
    }

    // ── Open / switch ──

    public Task<string?> OpenIssueDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _issueDrawerService.OpenIssueDrawerAsync(templateId, templates, notifyStateChanged));

    public Task<string?> SwitchToIssueDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _issueDrawerService.SwitchToIssueDrawerAsync(templateId, templates, notifyStateChanged));

    public Task<string?> OpenPrDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _prReviewDrawerService.OpenPrDrawerAsync(templateId, templates, notifyStateChanged));

    public Task<string?> SwitchToPrDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _prReviewDrawerService.SwitchToPrDrawerAsync(templateId, templates, notifyStateChanged));

    public Task<string?> OpenEpicDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _epicDrawerService.OpenEpicDrawerAsync(templateId, templates, notifyStateChanged));

    public Task<string?> SwitchToEpicDrawerAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task>? notifyStateChanged = null) =>
        RefreshThenOpenAsync(templateId, templates,
            () => _epicDrawerService.SwitchToEpicDrawerAsync(templateId, templates, notifyStateChanged));

    private async Task<string?> RefreshThenOpenAsync(
        TemplateId templateId,
        IReadOnlyList<PipelineJobTemplate> templates,
        Func<Task<string?>> open)
    {
        ArgumentNullException.ThrowIfNull(templates);
        if (templates.Any(t => t.Id == templateId.Value))
            await TryRefreshActiveIssuesAsync(templateId);
        return await open();
    }

    /// <summary>The badges are an aid: a drawer also opens when the active items can't be read.</summary>
    private async Task TryRefreshActiveIssuesAsync(TemplateId templateId)
    {
        try
        {
            // Not the drawer's token, as in IssueDrawerService: it is renewed only when the drawer opens.
            await _issueDrawerService.RefreshActiveIssuesAsync(templateId, CancellationToken.None);
        }
        catch (Exception)
        {
            // Ignored: the drawer opens with the badges it already has.
        }
    }

    // ── Issue drawer paging and label filters ──

    public Task<string?> DrawerNextPageAsync(Action? onProgress = null)
    {
        var state = _issueDrawerService.DrawerState;
        return state.Template is null || !state.HasMore
            ? Task.FromResult<string?>(null)
            : LoadIssuePageAsync(state.Page + 1, onProgress);
    }

    public Task<string?> DrawerPrevPageAsync(Action? onProgress = null)
    {
        var state = _issueDrawerService.DrawerState;
        return state.Template is null || state.Page <= 1
            ? Task.FromResult<string?>(null)
            : LoadIssuePageAsync(state.Page - 1, onProgress);
    }

    public Task<string?> DrawerToggleLabelAsync(string label, Action? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        var state = _issueDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ToggleLabel(label);
        return LoadIssuePageAsync(1, onProgress);
    }

    public Task<string?> DrawerClearLabelsAsync(Action? onProgress = null)
    {
        var state = _issueDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ClearLabelFilter();
        return LoadIssuePageAsync(1, onProgress);
    }

    private async Task<string?> LoadIssuePageAsync(int page, Action? onProgress)
    {
        var state = _issueDrawerService.DrawerState;
        if (state.Template is not { } template) return null;
        // Capture the load's token: a close or another template's open cancels it and renews the CTS.
        var token = state.CancellationToken;
        var error = await _issueDrawerService.LoadDrawerIssuesPageAsync(template, page);
        if (error is null && state.Template?.Id == template.Id && !token.IsCancellationRequested)
            _ = CheckDrawerDependenciesAsync(template, onProgress, token);
        return error;
    }

    // ── Pull request drawer paging and label filters ──

    public Task<string?> PrDrawerNextPageAsync()
    {
        var state = _prReviewDrawerService.DrawerState;
        return state.Template is null || !state.HasMore
            ? Task.FromResult<string?>(null)
            : LoadPrPageAsync(state.Page + 1);
    }

    public Task<string?> PrDrawerPrevPageAsync()
    {
        var state = _prReviewDrawerService.DrawerState;
        return state.Template is null || state.Page <= 1
            ? Task.FromResult<string?>(null)
            : LoadPrPageAsync(state.Page - 1);
    }

    public Task<string?> PrDrawerToggleLabelAsync(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var state = _prReviewDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ToggleLabel(label);
        return LoadPrPageAsync(1);
    }

    public Task<string?> PrDrawerClearLabelsAsync()
    {
        var state = _prReviewDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ClearLabelFilter();
        return LoadPrPageAsync(1);
    }

    private Task<string?> LoadPrPageAsync(int page) =>
        _prReviewDrawerService.DrawerState.Template is { } template
            ? _prReviewDrawerService.LoadPrDrawerPageAsync(template, page)
            : Task.FromResult<string?>(null);

    // ── Epic drawer paging and label filters ──

    public Task<string?> EpicDrawerNextPageAsync()
    {
        var state = _epicDrawerService.DrawerState;
        return state.Template is null || !state.HasMore
            ? Task.FromResult<string?>(null)
            : LoadEpicPageAsync(state.Page + 1);
    }

    public Task<string?> EpicDrawerPrevPageAsync()
    {
        var state = _epicDrawerService.DrawerState;
        return state.Template is null || state.Page <= 1
            ? Task.FromResult<string?>(null)
            : LoadEpicPageAsync(state.Page - 1);
    }

    public Task<string?> EpicDrawerToggleLabelAsync(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        var state = _epicDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ToggleLabel(label);
        return LoadEpicPageAsync(1);
    }

    public Task<string?> EpicDrawerClearLabelsAsync()
    {
        var state = _epicDrawerService.DrawerState;
        if (state.Template is null) return Task.FromResult<string?>(null);
        state.ClearLabelFilter();
        return LoadEpicPageAsync(1);
    }

    private Task<string?> LoadEpicPageAsync(int page) =>
        _epicDrawerService.DrawerState.Template is { } template
            ? _epicDrawerService.LoadEpicDrawerIssuesAsync(template, page)
            : Task.FromResult<string?>(null);

    // ── Dependency check ──

    public async Task CheckDrawerDependenciesAsync(Action onProgress)
    {
        ArgumentNullException.ThrowIfNull(onProgress);
        var drawer = _issueDrawerService.DrawerState;
        if (drawer.Template is not { } template) return;
        await CheckDrawerDependenciesAsync(template, onProgress, drawer.CancellationToken);
    }

    private async Task CheckDrawerDependenciesAsync(PipelineJobTemplate template, Action? onProgress, CancellationToken cancellationToken)
    {
        try
        {
            await _issueDrawerService.CheckDrawerDependenciesAsync(template, onProgress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected: the drawer was closed while the check ran.
        }
    }

    // ── Running and Queued badges of the drawers ──

    public WorkItemStatus? GetIssueProcessingStatus(string identifier) =>
        GetProcessingStatus(identifier, _issueDrawerService.DrawerState.Template?.IssueProviderId);

    public WorkItemStatus? GetPrProcessingStatus(string identifier) =>
        GetProcessingStatus(identifier, _prReviewDrawerService.DrawerState.Template?.RepoProviderId);

    public WorkItemStatus? GetEpicProcessingStatus(string identifier, string? projectEpicIssueProviderId) =>
        GetProcessingStatus(identifier, string.IsNullOrEmpty(projectEpicIssueProviderId)
            ? _epicDrawerService.DrawerState.Template?.IssueProviderId
            : projectEpicIssueProviderId);

    private WorkItemStatus? GetProcessingStatus(string identifier, string? providerId)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return string.IsNullOrEmpty(providerId)
            ? null
            : _issueDrawerService.GetIssueWorkItemStatus(identifier, providerId);
    }

    // ── Dispatch ──

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromIssueDrawerAsync(
        IssueSummary issue, string? projectId, [CallerMemberName] string action = "")
    {
        ArgumentNullException.ThrowIfNull(issue);
        return GuardedDispatchAsync(projectId, action, "Dispatch failed",
            () => _issueDrawerService.DispatchFromIssueDrawerAsync(issue));
    }

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromPrDrawerAsync(
        PullRequestSummary pr, string? projectId, [CallerMemberName] string action = "")
    {
        ArgumentNullException.ThrowIfNull(pr);
        return GuardedDispatchAsync(projectId, action, "Failed to dispatch PR review",
            () => _prReviewDrawerService.DispatchFromPrDrawerAsync(pr));
    }

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchReworkFromPrDrawerAsync(
        PullRequestSummary pr, string? projectId, [CallerMemberName] string action = "")
    {
        ArgumentNullException.ThrowIfNull(pr);
        return GuardedDispatchAsync(projectId, action, "Failed to dispatch PR rework",
            () => _prReviewDrawerService.DispatchReworkFromPrDrawerAsync(pr));
    }

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromEpicDrawerAsync(
        IssueSummary issue, string? projectId, [CallerMemberName] string action = "")
    {
        ArgumentNullException.ThrowIfNull(issue);
        return GuardedDispatchAsync(projectId, action, "Dispatch failed",
            () => _epicDrawerService.DispatchFromEpicDrawerAsync(issue));
    }

    private async Task<(bool Success, string? Error, string? SuccessMessage)> GuardedDispatchAsync(
        string? projectId,
        string action,
        string failurePrefix,
        Func<Task<(bool Success, string? Error, string? SuccessMessage)>> dispatch)
    {
        if (await DeniedAsync(AccessRole.Operator, projectId, action) is { } denied) return (false, denied, null);
        try
        {
            return await dispatch();
        }
        catch (Exception ex)
        {
            return (false, $"{failurePrefix}: {ex.Message}", null);
        }
    }

    private async Task<string?> DeniedAsync(AccessRole role, string? projectId, string action)
    {
        try
        {
            await _guard.DemandAsync(role, projectId, action);
            return null;
        }
        catch (AccessDeniedException)
        {
            return AccessDeniedException.UserMessage;
        }
    }
}
