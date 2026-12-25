using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using CodingAgent.Pipeline.Models;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Adding and removing repositories on the Pipelines page: what the form "Add repository" refuses, and that a saved
/// repository appears in the table. The rights and the projects are in <see cref="ProjectConnectionsTests"/>.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class TemplateValidationTests : E2ETestBase
{
    private readonly List<string> _requests = [];

    public TemplateValidationTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task AddRepository_WithoutCredentials_NamesTheMissingFields_WithoutCallingTheApi()
    {
        var form = await OpenFormAsync();

        await form.SubmitAsync();

        await Assertions.Expect(form.Part(AddRepositoryPageObject.Repository).Locator("[data-testid='part-error']")).ToBeVisibleAsync();
        await Assertions.Expect(form.Error.Filter(new() { HasText = "Display Name is required." })).ToBeVisibleAsync();
        Assert.DoesNotContain(_requests, r => r.StartsWith("POST", StringComparison.Ordinal) && r.EndsWith("/repositories", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddRepository_RepositoryAlreadyInUse_IsRefused()
    {
        await Fixture.ConfigStore.SaveTemplateAsync(WellKnownIds.DefaultProjectId, new PipelineJobTemplate
        {
            Id = "existing-template",
            Name = "Existing Template",
            IssueProviderId = "issue-e2e",
            RepoProviderId = "repo-e2e",
            Enabled = true
        }, CancellationToken.None);
        var form = await OpenFormAsync();
        await ChooseStoredConnectionsAsync(form);
        await form.NameInput.FillAsync("Duplicate");

        await form.SubmitAsync();

        await Assertions.Expect(form.Error.First).ToContainTextAsync("Existing Template");
        var templates = await Fixture.ConfigStore.LoadAllTemplatesAsync(CancellationToken.None);
        Assert.DoesNotContain(templates, t => t.Name == "Duplicate");
    }

    [Fact]
    public async Task AddRepository_WithStoredConnections_AppearsInTheTable()
    {
        var form = await OpenFormAsync();
        await ChooseStoredConnectionsAsync(form);
        await form.NameInput.FillAsync("New Repository");

        await form.SaveAsync();
        await new AgentCodingPage(Page, BaseUrl).NavigateAsync();

        await Assertions.Expect(Page.Locator(".monitoring-table")).ToContainTextAsync("New Repository");
    }

    [Fact]
    public async Task AddRepository_Cancel_LeavesTheForm_AndSavesNothing()
    {
        await OpenFormAsync();

        await Page.ClickAsync("div.form-buttons button.btn-cancel");

        await Assertions.Expect(Page.Locator("[data-testid='add-repository-save']")).ToHaveCountAsync(0);
        Assert.Empty(await Fixture.ConfigStore.LoadAllTemplatesAsync(CancellationToken.None));
    }

    private async Task<AddRepositoryPageObject> OpenFormAsync()
    {
        Page.Request += (_, request) => _requests.Add($"{request.Method} {request.Url}");
        var form = new AddRepositoryPageObject(Page, BaseUrl);
        await form.OpenFromPipelinesAsync("Default");
        return form;
    }

    private static async Task ChooseStoredConnectionsAsync(AddRepositoryPageObject form)
    {
        await form.UseExistingAsync(AddRepositoryPageObject.Repository, "E2E Repo Provider");
        await form.ChooseAsync(AddRepositoryPageObject.Tracker, "Another connection");
        await form.UseExistingAsync(AddRepositoryPageObject.Tracker, "E2E Issue Provider");
        await form.ChooseAsync(AddRepositoryPageObject.Ci, "None");
    }

    [Fact]
    public async Task RemoveTemplate_ConfirmDialog_RemovesFromTable()
    {
        // Arrange: seed a template
        await Fixture.ConfigStore.SaveTemplateAsync(WellKnownIds.DefaultProjectId, new PipelineJobTemplate
        {
            Id = "template-to-remove",
            Name = "Template To Remove",
            IssueProviderId = "issue-e2e",
            RepoProviderId = "repo-e2e",
            Enabled = true
        }, CancellationToken.None);

        // Act: navigate
        var codingPage = new AgentCodingPage(Page, BaseUrl);
        await codingPage.NavigateAsync();

        // Verify template is in the table
        var tableText = await Page.TextContentAsync(".monitoring-table");
        Assert.Contains("Template To Remove", tableText);

        // Click Remove button
        await Page.ClickAsync("button.btn-delete:has-text('Remove')");

        // Wait for confirmation dialog to appear
        await Page.WaitForSelectorAsync(".agent-detail-confirm", new() { Timeout = 5_000 });

        // Assert: confirmation dialog appears
        var confirmDialog = Page.Locator(".agent-detail-confirm");
        var confirmCount = await confirmDialog.CountAsync();
        Assert.True(confirmCount > 0, "Confirmation dialog should appear after clicking Remove");

        var confirmText = await confirmDialog.TextContentAsync();
        Assert.Contains("Template To Remove", confirmText);

        // Act: confirm removal
        await Page.ClickAsync(".confirm-buttons button.btn-delete:has-text('Remove')");

        // Wait for confirmation dialog to disappear and success message to appear
        await Page.WaitForSelectorAsync(".agent-detail-confirm", new() { State = WaitForSelectorState.Hidden, Timeout = 5_000 });

        // Assert: template is removed — either the table no longer contains it, or the table is gone entirely (0 templates)
        var tableExists = await Page.Locator(".monitoring-table").CountAsync();
        if (tableExists > 0)
        {
            var tableTextAfter = await Page.TextContentAsync(".monitoring-table");
            Assert.DoesNotContain("Template To Remove", tableTextAfter);
        }
        // If table doesn't exist, the template was the only one and removal succeeded

        // Assert: success message appears
        var successMsg = await Page.QuerySelectorAsync(".settings-status.status-success");
        Assert.NotNull(successMsg);
    }
}
