using System.Text;
using CodingAgent.Web.E2ETests.Infrastructure;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.PageObjects;

/// <summary>
/// Page object for the form "Add pipeline" (/projects/{id}/pipelines/new) and for the fields of a connection, which
/// the project's Connections tab shows too.
/// </summary>
public sealed class AddPipelinePageObject(IPage page, string baseUrl)
{
    public const string Repository = "part-repository";
    public const string Tracker = "part-tracker";
    public const string Ci = "part-ci";
    public const string Work = "part-work";

    // ── Navigation ───────────────────────────────────────────────────────

    /// <summary>
    /// Opens the form from the Pipelines page, as a user does. <paramref name="project"/> answers the question which project
    /// the repository belongs to; it is asked only when the user administers several.
    /// </summary>
    public async Task OpenFromPipelinesAsync(string? project = null)
    {
        await new AgentCodingPage(page, baseUrl).NavigateAsync();
        await page.ClickAsync("button.btn-add:has-text('Add pipeline')");
        if (project is not null)
        {
            await page.SelectOptionAsync("#add-pipeline-target", new SelectOptionValue { Label = project });
            await page.ClickAsync("[data-testid='add-pipeline-project'] button.btn-save");
        }
        await WaitForFormAsync();
    }

    public async Task NavigateAsync(string projectId)
    {
        await page.GotoCockpitPageAsync($"{baseUrl}/projects/{projectId}/pipelines/new");
        await WaitForFormAsync();
    }

    public Task WaitForFormAsync() => page.WaitForInteractiveAsync("[data-testid='add-pipeline-save']");

    // ── The parts ────────────────────────────────────────────────────────

    public ILocator Part(string part) => page.Locator($"[data-testid='{part}']");

    /// <summary>Chooses "Same as repository", "Another connection" or "None" for the tracker or the CI.</summary>
    public Task ChooseAsync(string part, string title) =>
        Part(part).Locator(".choice-card").Filter(new() { HasText = title }).Locator("input").CheckAsync();

    /// <summary>Takes a stored connection for the part, by its name.</summary>
    public Task UseExistingAsync(string part, string name) =>
        Part(part).Locator("[data-testid='connection-existing']").SelectOptionAsync(new SelectOptionValue { Label = name });

    /// <summary>The names in a select, group headings left out.</summary>
    public static async Task<IReadOnlyList<string>> OptionsAsync(ILocator select) =>
        (await select.Locator("option").AllTextContentsAsync()).Select(t => t.Trim()).ToList();

    public ILocator ProviderOf(string part) => Part(part).Locator("[data-testid='connection-provider']");

    public ILocator ExistingOf(string part) => Part(part).Locator("[data-testid='connection-existing']");

    public ILocator BrainSelect => page.Locator("[data-testid='repository-brain']");

    public ILocator NameInput => page.Locator("[data-testid='repository-name']");

    /// <summary>Fills the fields of a GitHub App connection inside <paramref name="scope"/>.</summary>
    public static async Task FillGitHubAsync(ILocator scope, string owner, string repository)
    {
        await scope.Locator("[data-testid='connection-provider']").SelectOptionAsync("GitHub");
        await FieldOf(scope, "Client ID").FillAsync("Iv1.e2e");
        await FieldOf(scope, "Installation ID").FillAsync("4711");
        await scope.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
        {
            Name = "app.pem", MimeType = "application/x-pem-file", Buffer = Encoding.UTF8.GetBytes("pem-content"),
        });
        await Assertions.Expect(scope.Locator(".key-status")).ToContainTextAsync("Key loaded");
        await FieldOf(scope, "Owner").FillAsync(owner);
        await FieldOf(scope, "Repository").FillAsync(repository);
    }

    /// <summary>Fills the fields of a GitLab connection inside <paramref name="scope"/>.</summary>
    public static async Task FillGitLabAsync(ILocator scope, string projectId)
    {
        await scope.Locator("[data-testid='connection-provider']").SelectOptionAsync("GitLab");
        await FieldOf(scope, "Access Token").FillAsync("glpat-e2e");
        await FieldOf(scope, "Project ID").FillAsync(projectId);
    }

    private static ILocator FieldOf(ILocator scope, string label) =>
        scope.Locator($"[data-testid='connection-part'] .form-group:has(label:text-is('{label}')) input");

    // ── Save ─────────────────────────────────────────────────────────────

    public Task SubmitAsync() => page.ClickAsync("[data-testid='add-pipeline-save']");

    /// <summary>Saves the form and waits for the page of the new pipeline. Returns the pipeline's ID.</summary>
    public async Task<string> SaveAsync()
    {
        await SubmitAsync();
        await page.WaitForURLAsync(url => url.Contains("/pipelines/") && !url.EndsWith("/pipelines/new"), new() { Timeout = 15_000 });
        return page.Url[(page.Url.LastIndexOf('/') + 1)..];
    }

    /// <summary>What the form refused, at the part it belongs to or above the buttons.</summary>
    public ILocator Error => page.Locator("[data-testid='part-error'], [data-testid='add-pipeline-error']");
}
