using CodingAgent.Web.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.PageObjects;

/// <summary>
/// Page object for the Consolidation page at /consolidation.
/// Encapsulates navigation and interactions with the brains and refactoring scans tables,
/// harness suggestions section, run history table, and trigger buttons.
/// </summary>
public sealed class ConsolidationPage
{
    private readonly IPage _page;
    private readonly string _baseUrl;

    public ConsolidationPage(IPage page, string baseUrl)
    {
        _page = page;
        _baseUrl = baseUrl;
    }

    /// <summary>
    /// Navigates to the standalone Consolidation page at /consolidation and waits for it to render.
    /// </summary>
    public async Task NavigateAsync()
    {
        await _page.GotoCockpitPageAsync($"{_baseUrl}/consolidation");

        // Wait for the Consolidation header, then for the content sections to attach.
        await _page.WaitForSelectorAsync("h1", new() { Timeout = 15_000 });
        // The prerendered HTML already holds the tables and the run table; the circuit then re-runs
        // OnInitializedAsync and shows "Loading..." until LoadDataAsync returns. Reads (and clicks,
        // which a prerendered button drops) must wait for no placeholder.
        // Note: Consolidation uses .monitoring-empty (not .cockpit-empty) for its content placeholder
        // — this page-specific wait is separate from the layout-level .auth-authorizing check that
        // GotoCockpitPageAsync already performs.
        await _page.WaitForFunctionAsync(
            "() => !!document.querySelector('[data-testid=\"consolidation-brains\"] .monitoring-table, .monitoring-empty') && " +
            "![...document.querySelectorAll('.monitoring-empty')].some(e => e.textContent.trim() === 'Loading...')",
            null,
            new() { Timeout = 15_000 });
    }

    /// <summary>Gets the page title text.</summary>
    public async Task<string?> GetPageTitleAsync()
    {
        return await _page.TextContentAsync("h1");
    }

    /// <summary>Gets the number of refactoring scan rows displayed on the page.</summary>
    public async Task<int> GetScanRowCountAsync()
    {
        var rows = await _page.QuerySelectorAllAsync("[data-testid='consolidation-scan-row']");
        return rows.Count;
    }

    /// <summary>Checks if the "No enabled templates" empty state is shown.</summary>
    public async Task<bool> IsNoTemplatesMessageVisibleAsync()
    {
        var element = await _page.QuerySelectorAsync(".monitoring-empty:has-text('No enabled templates')");
        return element is not null;
    }

    /// <summary>Gets the pipeline name of a refactoring scan row by index.</summary>
    public async Task<string?> GetScanRowPipelineAsync(int index)
    {
        var names = await _page.QuerySelectorAllAsync("[data-testid='consolidation-scan-row'] td:first-child strong");
        if (index >= names.Count) return null;
        return await names[index].TextContentAsync();
    }

    /// <summary>Checks if the Brain Consolidation button is visible for a pipeline's brain row.</summary>
    public async Task<bool> IsBrainButtonVisibleAsync(string templateName)
    {
        var button = await _page.QuerySelectorAsync(
            $"[data-testid='consolidation-brain-row']:has-text('{templateName}') button:has-text('Brain Consolidation')");
        return button is not null;
    }

    /// <summary>Checks if the Refactoring Scan button is visible for a pipeline's scan row.</summary>
    public async Task<bool> IsRefactoringButtonVisibleAsync(string templateName)
    {
        var button = await _page.QuerySelectorAsync(
            $"[data-testid='consolidation-scan-row']:has-text('{templateName}') button:has-text('Refactoring Scan')");
        return button is not null;
    }

    /// <summary>Clicks the Brain Consolidation trigger button for a pipeline's brain row.</summary>
    public async Task ClickBrainConsolidationAsync(string templateName)
    {
        await _page.ClickAsync(
            $"[data-testid='consolidation-brain-row']:has-text('{templateName}') button:has-text('Brain Consolidation')");
    }

    /// <summary>
    /// Clicks the Brain Consolidation trigger button for a pipeline's brain row, bypassing Playwright's
    /// enabled/stable check (Force=true). Use for the second click in double-click dedup
    /// tests where the button may have been disabled by the first click before this fires.
    /// </summary>
    public async Task ClickBrainConsolidationForcedAsync(string templateName)
    {
        await _page.ClickAsync(
            $"[data-testid='consolidation-brain-row']:has-text('{templateName}') button:has-text('Brain Consolidation')",
            new PageClickOptions { Force = true });
    }

    /// <summary>Clicks the Refactoring Scan trigger button for a pipeline's scan row (opens the pre-flight modal).</summary>
    public async Task ClickRefactoringScanAsync(string templateName)
    {
        await _page.ClickAsync(
            $"[data-testid='consolidation-scan-row']:has-text('{templateName}') button:has-text('Refactoring Scan')");
    }

    /// <summary>Confirms the refactoring scan pre-flight modal by clicking the Start Scan button.</summary>
    public async Task ConfirmRefactoringModalAsync()
    {
        await _page.ClickAsync(".modal-card button.btn-save:has-text('Start Scan')");
    }

    /// <summary>Cancels the refactoring scan pre-flight modal.</summary>
    public async Task CancelRefactoringModalAsync()
    {
        await _page.ClickAsync(".modal-card button.btn-cancel:has-text('Cancel')");
    }

    /// <summary>Checks if the refactoring scan pre-flight modal is visible.</summary>
    public async Task<bool> IsRefactoringModalVisibleAsync()
    {
        var modal = await _page.QuerySelectorAsync(".modal-overlay .modal-card h3#refactoring-modal-title");
        return modal is not null;
    }

    /// <summary>
    /// Waits for the refactoring scan pre-flight modal to appear and returns true, or returns
    /// false if it does not appear within the timeout. Use this instead of
    /// <see cref="IsRefactoringModalVisibleAsync"/> immediately after a click, because Blazor
    /// renders the modal asynchronously and <c>QuerySelectorAsync</c> can return null before the
    /// DOM has updated.
    /// </summary>
    public async Task<bool> WaitForRefactoringModalAsync(int timeoutMs = 10_000)
    {
        try
        {
            await _page.WaitForSelectorAsync(
                ".modal-overlay .modal-card h3#refactoring-modal-title",
                new() { Timeout = timeoutMs, State = WaitForSelectorState.Visible });
            return true;
        }
        catch (Microsoft.Playwright.PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>Clicks the Generate Suggestions button.</summary>
    public async Task ClickGenerateSuggestionsAsync()
    {
        await _page.ClickAsync("button:has-text('Generate Suggestions')");
    }

    /// <summary>Checks if the "No suggestions generated yet" empty state is shown.</summary>
    public async Task<bool> IsNoSuggestionsMessageVisibleAsync()
    {
        var element = await _page.QuerySelectorAsync(".monitoring-empty:has-text('No suggestions generated yet')");
        return element is not null;
    }

    /// <summary>Gets the harness suggestions metadata text (generated date, run count, success rate).</summary>
    public async Task<string?> GetSuggestionsMetaAsync()
    {
        var element = await _page.QuerySelectorAsync(".consolidation-suggestions-meta");
        return element is not null ? await element.TextContentAsync() : null;
    }

    /// <summary>Gets the number of suggestion items displayed.</summary>
    public async Task<int> GetSuggestionItemCountAsync()
    {
        var items = await _page.QuerySelectorAllAsync(".consolidation-suggestion-item");
        return items.Count;
    }

    /// <summary>Gets the text of a specific suggestion item by index.</summary>
    public async Task<string?> GetSuggestionTextAsync(int index)
    {
        var items = await _page.QuerySelectorAllAsync(".consolidation-suggestion-text");
        if (index >= items.Count) return null;
        return await items[index].TextContentAsync();
    }

    /// <summary>Gets the number of rows in the run history table.</summary>
    public async Task<int> GetRunHistoryRowCountAsync()
    {
        var rows = await _page.QuerySelectorAllAsync(".consolidation-history-table tbody tr");
        return rows.Count;
    }

    /// <summary>Checks if the "No consolidation runs yet" empty state is shown.</summary>
    public async Task<bool> IsNoRunsMessageVisibleAsync()
    {
        var element = await _page.QuerySelectorAsync(".monitoring-empty:has-text('No consolidation runs yet')");
        return element is not null;
    }

    /// <summary>Gets the status message text (success or error feedback after trigger).</summary>
    public async Task<string?> GetStatusMessageAsync()
    {
        var element = await _page.QuerySelectorAsync(".consolidation-status-message");
        return element is not null ? await element.TextContentAsync() : null;
    }

    /// <summary>Checks if the status message is an error.</summary>
    public async Task<bool> IsStatusMessageErrorAsync()
    {
        var element = await _page.QuerySelectorAsync(".consolidation-status-error");
        return element is not null;
    }

    /// <summary>Waits for the run history table to have at least the specified number of rows.</summary>
    public async Task WaitForRunHistoryCountAsync(int minCount, int timeoutMs = 10_000)
    {
        await _page.WaitForFunctionAsync(
            $"() => document.querySelectorAll('.consolidation-history-table tbody tr').length >= {minCount}",
            null,
            new() { Timeout = timeoutMs });
    }

    /// <summary>Waits for a status message to appear on the page.</summary>
    public async Task WaitForStatusMessageAsync(int timeoutMs = 10_000)
    {
        await _page.WaitForSelectorAsync(".consolidation-status-message", new() { Timeout = timeoutMs });
    }

    /// <summary>Gets the text content of a specific run history row cell.</summary>
    public async Task<string?> GetRunHistoryRowTextAsync(int rowIndex)
    {
        var rows = await _page.QuerySelectorAllAsync(".consolidation-history-table tbody tr");
        if (rowIndex >= rows.Count) return null;
        return await rows[rowIndex].TextContentAsync();
    }

    /// <summary>Checks if the Brain Consolidation button is disabled for a pipeline's brain row.</summary>
    public async Task<bool> IsBrainButtonDisabledAsync(string templateName)
    {
        var button = await _page.QuerySelectorAsync(
            $"[data-testid='consolidation-brain-row']:has-text('{templateName}') button:has-text('Brain Consolidation')");
        if (button is null) return false;
        return await button.IsDisabledAsync();
    }

    /// <summary>Checks if the Generate Suggestions button is disabled.</summary>
    public async Task<bool> IsGenerateSuggestionsDisabledAsync()
    {
        var button = await _page.QuerySelectorAsync("button:has-text('Generate Suggestions')");
        if (button is null) return false;
        return await button.IsDisabledAsync();
    }

    /// <summary>Checks if the Refactoring Scan button is disabled for a pipeline's scan row.</summary>
    public async Task<bool> IsRefactoringButtonDisabledAsync(string templateName)
    {
        var button = await _page.QuerySelectorAsync(
            $"[data-testid='consolidation-scan-row']:has-text('{templateName}') button:has-text('Refactoring Scan')");
        if (button is null) return false;
        return await button.IsDisabledAsync();
    }

    /// <summary>Clicks the Cancel button for a Pending run in the run history table by row index (0-based).</summary>
    public async Task ClickCancelRunAsync(int rowIndex)
    {
        // The Cancel button uses class btn-cancel-run and is only rendered for Pending rows
        // with a WorkItemId. Selector is scoped to the specific row by nth-child (1-based).
        await _page.ClickAsync(
            $".consolidation-history-table tbody tr:nth-child({rowIndex + 1}) button.btn-cancel-run");
    }
}
