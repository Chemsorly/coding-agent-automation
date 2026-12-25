using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using CodingAgent.Pipeline.Models;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// E2E tests for taking a repository out of a project on its Pipelines tab: "Move to…" puts it into another project,
/// so it is never left in none (issue #3119, scenario #3101), and Remove deletes it after a question.
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class ProjectTemplateRemoveTests : E2ETestBase
{
    private const string RepositoryName = "E2E Repository";

    public ProjectTemplateRemoveTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task MoveToDefault_ListsTheRepositoryThere()
    {
        await SeedRepositoryAsync(E2ETestSignIn.TeamProjectId);
        var page = await OpenRepositoriesAsync(E2ETestSignIn.TeamProjectId);
        Assert.Equal([RepositoryName], await page.GetTemplateNamesAsync());

        await page.MoveTemplateAsync(RepositoryName, WellKnownIds.DefaultProjectId);
        await Assertions.Expect(page.Status).ToContainTextAsync($"Moved \"{RepositoryName}\" to Default.");
        Assert.Empty(await page.GetTemplateNamesAsync());

        page = await OpenRepositoriesAsync(WellKnownIds.DefaultProjectId);
        Assert.Equal([RepositoryName], await page.GetTemplateNamesAsync());
    }

    [Fact]
    public async Task Remove_AsksFirst_AndKeepsTheConnections()
    {
        await SeedRepositoryAsync(E2ETestSignIn.TeamProjectId);
        var page = await OpenRepositoriesAsync(E2ETestSignIn.TeamProjectId);

        await page.ClickRemovePipelineAsync(RepositoryName);
        await Assertions.Expect(page.RemoveConfirm).ToContainTextAsync(
            $"Remove \"{RepositoryName}\"? Agents stop working on it from the next poll cycle. Its runs and its connections stay.");
        await page.RemoveConfirm.Locator("button.btn-delete").ClickAsync();

        await Assertions.Expect(page.Status).ToContainTextAsync($"Removed \"{RepositoryName}\".");
        Assert.Empty(await page.GetTemplateNamesAsync());
        Assert.Empty(await Fixture.ConfigStore.LoadAllTemplatesAsync(CancellationToken.None));
        Assert.NotNull(await Fixture.ConfigStore.GetProviderConfigByIdAsync("repo-e2e", ProviderKind.Repository, CancellationToken.None));
    }

    private async Task<ProjectDetailPage> OpenRepositoriesAsync(string projectId)
    {
        var page = new ProjectDetailPage(Page, BaseUrl);
        await page.NavigateAsync(projectId);
        await page.SelectTabAsync("Pipelines");
        return page;
    }

    private Task SeedRepositoryAsync(string projectId) => Fixture.ConfigStore.SaveTemplateAsync(projectId, new PipelineJobTemplate
    {
        Id = "e2e-repository",
        Name = RepositoryName,
        IssueProviderId = "issue-e2e",
        RepoProviderId = "repo-e2e",
        Enabled = true
    }, CancellationToken.None);
}
