using CodingAgent.Web.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.PageObjects;

/// <summary>
/// Page object for the project detail page at <c>/projects/{id}</c>.
/// Wraps the Overview tab fields exposed by <c>ProjectDetailSection.razor</c> and the
/// Pipelines and Settings tabs.
/// </summary>
public sealed class ProjectDetailPage
{
    private readonly IPage _page;
    private readonly string _baseUrl;

    public ProjectDetailPage(IPage page, string baseUrl)
    {
        _page = page;
        _baseUrl = baseUrl;
    }

    // ── Navigation ───────────────────────────────────────────────────────

    /// <summary>
    /// Navigates to <c>/projects/{projectId}</c>, waits for the Overview tab button, and then
    /// waits for Blazor's async <c>OnParametersSetAsync</c>/<c>LoadDataAsync</c> to complete.
    /// <para>
    /// A full-page navigation via <c>GotoCockpitPageAsync</c> renders <c>ProjectDetailSection</c>
    /// with its initial state first (synchronously), then begins an async HTTP data load. Until
    /// that load completes and re-renders, any DOM fill (e.g. FillDescriptionAsync) is overwritten
    /// by the re-render. The extra wait ensures the component is stable before callers interact
    /// with form fields.
    /// </para>
    /// Does NOT wait for the <c>&lt;h2&gt;</c> text — a new, unsaved project has an empty name.
    /// </summary>
    public async Task NavigateAsync(string projectId)
    {
        await _page.GotoCockpitPageAsync($"{_baseUrl}/projects/{projectId}");
        await _page.WaitForSelectorAsync(".tab-btn:has-text('Overview')", new() { Timeout = 15_000 });
        // Wait for the async data load (LoadDataAsync) to complete and the component to
        // reach its stable, loaded state before callers fill form fields. Without this,
        // the re-render triggered by LoadDataAsync will overwrite values that were filled
        // immediately after navigation.
        await _page.WaitForInteractiveAsync("[data-testid='project-description-input']", 10_000);
        await _page.WaitForSettledAsync();
    }

    // ── Tab navigation ───────────────────────────────────────────────────

    /// <summary>
    /// Clicks the tab button with the given text. For <c>"Pipelines"</c>, also waits for its
    /// "Add pipeline" link to confirm the tab content has loaded.
    /// </summary>
    public async Task SelectTabAsync(string tabText)
    {
        await _page.ClickAsync($".tab-btn:text-is('{tabText}')");
        if (tabText == "Pipelines")
        {
            await _page.WaitForSelectorAsync("[data-testid='add-pipeline']", new() { Timeout = 10_000 });
        }
    }

    // ── Overview tab actions ─────────────────────────────────────────────

    /// <summary>
    /// Sets the Name field value and waits until the page has
    /// processed the change, before the save button is clicked.
    /// Pattern from <c>RepositoryPageObject.SetSteeringContentAsync</c>.
    /// </summary>
    public async Task FillNameAsync(string name)
    {
        await _page.FillAsync("[data-testid='project-name-input']", name);
        await _page.WaitForSettledAsync();
    }

    /// <summary>
    /// Sets the Description field value and waits until the page has
    /// processed the change, before the save button is clicked.
    /// Pattern from <c>RepositoryPageObject.SetSteeringContentAsync</c>.
    /// </summary>
    public async Task FillDescriptionAsync(string description)
    {
        await _page.FillAsync("[data-testid='project-description-input']", description);
        await _page.WaitForSettledAsync();
    }

    /// <summary>
    /// Selects the epic issue provider by its config ID (matches the <c>value</c> attribute
    /// of the option, which is <c>provider.Id</c>) and waits until the
    /// page has processed the change, before <c>SaveOverviewAsync</c> is called.
    /// Pattern from <c>ProjectSwitcher.SelectByValueAsync</c>.
    /// </summary>
    public async Task SelectEpicIssueProviderAsync(string providerId)
    {
        await _page.SelectOptionAsync("[data-testid='project-epic-provider-select']", providerId);
        await _page.WaitForSettledAsync();
    }

    /// <summary>
    /// Clicks Save Overview and waits for the success inline-status message.
    /// Note: the <c>InlineStatus</c> component lives in <c>ProjectPage.razor</c> (the wrapper),
    /// not inside <c>ProjectDetailSection.razor</c>.
    /// </summary>
    public async Task SaveOverviewAsync()
    {
        await _page.ClickAsync("[data-testid='project-save-overview']");
        await _page.WaitForSelectorAsync(".inline-status-success:has-text('Project overview saved.')", new() { Timeout = 10_000 });
    }

    // ── Pipelines tab ─────────────────────────────────────────────────

    /// <summary>
    /// Returns the names of all pipelines of the project, in DOM order.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetTemplateNamesAsync()
    {
        var names = _page.Locator("[data-testid='pipeline-card'] .template-name");
        var count = await names.CountAsync();
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var text = await names.Nth(i).InnerTextAsync();
            result.Add(text.Trim());
        }
        return result;
    }

    /// <summary>
    /// Moves the template named <paramref name="templateName"/> to the project identified by
    /// <paramref name="targetProjectId"/> using the move select in the pipeline's card.
    /// </summary>
    public async Task MoveTemplateAsync(string templateName, string targetProjectId) =>
        await _page.SelectOptionAsync(
            $".pipeline-card:has(.template-name:text-is('{templateName}')) select.template-move-select",
            targetProjectId);

    /// <summary>Clicks Remove on the pipeline; the question it opens is <see cref="RemoveConfirm"/>.</summary>
    public Task ClickRemovePipelineAsync(string name) =>
        _page.ClickAsync($".pipeline-card:has(.template-name:text-is('{name}')) [data-testid='remove-pipeline']");

    public ILocator RemoveConfirm => _page.Locator("[data-testid='remove-pipeline-confirm']");

    /// <summary>The row of a connection on the Pipelines tab.</summary>
    public ILocator ConnectionRow(string name) =>
        _page.Locator($"[data-testid='connection-row']:has(strong:text-is('{name}'))");

    /// <summary>Opens the form for a new connection; <paramref name="usedAs"/> is "Repository", "Brain", "Issue tracker" or "CI".</summary>
    public async Task<ILocator> AddConnectionAsync(string usedAs, string name)
    {
        await _page.ClickAsync("button.btn-add:has-text('Add a brain')");
        var form = _page.Locator("[data-testid='connection-form']");
        await form.Locator("[data-testid='connection-purpose']").SelectOptionAsync(new SelectOptionValue { Label = usedAs });
        await form.Locator("[data-testid='connection-name']").FillAsync(name);
        return form;
    }

    // ── Settings tab ─────────────────────────────────────────────────────

    /// <summary>Overrides a setting through "Add override" and returns its row.</summary>
    public async Task<ILocator> AddOverrideAsync(string setting)
    {
        await _page.ClickAsync("[data-testid='add-override']");
        await _page.ClickAsync($"[data-add-setting='{setting}']");
        return _page.Locator($"[data-setting='{setting}']");
    }

    // ── Notifications tab ────────────────────────────────────────────────

    /// <summary>Opens the add form and fills the name and URL (type defaults to Discord).</summary>
    public async Task AddNotificationDestinationAsync(string name, string url)
    {
        await _page.WaitForSelectorAsync("[data-testid='project-destination-add']", new() { Timeout = 10_000 });
        await _page.ClickAsync("[data-testid='project-destination-add']");
        await _page.WaitForSelectorAsync("[data-testid='project-destination-form']", new() { Timeout = 10_000 });
        await _page.FillAsync("[data-testid='project-destination-name']", name);
        await _page.FillAsync("[data-testid='project-destination-url']", url);
        await _page.WaitForSettledAsync();
    }

    /// <summary>Clicks Send test in the destination form.</summary>
    public async Task SendNotificationTestAsync()
    {
        await _page.ClickAsync("[data-testid='project-destination-test']");
    }

    /// <summary>Clicks Save destination and waits for the form to close.</summary>
    public async Task SaveNotificationDestinationAsync()
    {
        await _page.ClickAsync("[data-testid='project-destination-save']");
        await _page.WaitForSelectorAsync("[data-testid='project-destination-form']",
            new() { State = WaitForSelectorState.Hidden, Timeout = 10_000 });
    }

    /// <summary>Clicks Save notifications and waits for the saved status.</summary>
    public async Task SaveNotificationsAsync()
    {
        await _page.ClickAsync("[data-testid='project-notifications-save']");
        await _page.WaitForSelectorAsync(".inline-status-success:has-text('Project notifications saved.')",
            new() { Timeout = 10_000 });
    }

    /// <summary>Opens the edit form for the destination row at <paramref name="index"/>.</summary>
    public async Task EditNotificationDestinationAsync(int index)
    {
        await _page.ClickAsync($"[data-testid='project-destination-row-{index}'] .btn-edit");
        await _page.WaitForSelectorAsync("[data-testid='project-destination-form']", new() { Timeout = 10_000 });
    }

    /// <summary>Clicks Remove on the row and confirms the deletion.</summary>
    public async Task RemoveNotificationDestinationAsync(int index)
    {
        await _page.ClickAsync($"[data-testid='project-destination-row-{index}'] .btn-delete");
        await _page.WaitForSelectorAsync("[data-testid='project-destination-confirm']", new() { Timeout = 10_000 });
        await _page.ClickAsync("[data-testid='project-destination-remove-confirm']");
    }

    // ── Locators ─────────────────────────────────────────────────────────

    /// <summary>The inline-status element (success or error) on the page.</summary>
    public ILocator Status => _page.Locator(".inline-status");
}
