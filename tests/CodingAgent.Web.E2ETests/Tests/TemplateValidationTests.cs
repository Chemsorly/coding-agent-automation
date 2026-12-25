using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using CodingAgent.Pipeline.Models;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Adding pipelines on the Pipelines page: what the form "Add pipeline" refuses, and that a saved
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

        await Assertions.Expect(form.Part(AddPipelinePageObject.Repository).Locator("[data-testid='part-error']")).ToBeVisibleAsync();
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

        await Assertions.Expect(Page.Locator("[data-testid='add-pipeline-save']")).ToHaveCountAsync(0);
        Assert.Empty(await Fixture.ConfigStore.LoadAllTemplatesAsync(CancellationToken.None));
    }

    private async Task<AddPipelinePageObject> OpenFormAsync()
    {
        Page.Request += (_, request) => _requests.Add($"{request.Method} {request.Url}");
        var form = new AddPipelinePageObject(Page, BaseUrl);
        await form.OpenFromPipelinesAsync("Default");
        return form;
    }

    private static async Task ChooseStoredConnectionsAsync(AddPipelinePageObject form)
    {
        await form.UseExistingAsync(AddPipelinePageObject.Repository, "E2E Repo Provider");
        await form.ChooseAsync(AddPipelinePageObject.Tracker, "Another connection");
        await form.UseExistingAsync(AddPipelinePageObject.Tracker, "E2E Issue Provider");
        await form.ChooseAsync(AddPipelinePageObject.Ci, "None");
    }
}
