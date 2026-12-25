using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.E2ETests.Infrastructure;
using CodingAgent.Web.E2ETests.PageObjects;
using CodingAgent.Web.Ui;
using Microsoft.Playwright;

namespace CodingAgent.Web.E2ETests.Tests;

/// <summary>
/// Spec 062 requirement 14.4: connections of a project, from the form "Add pipeline" to the run that uses them, as the
/// global admin and as the admin of one project ("E2E Team").
/// </summary>
[Trait("Category", "E2E")]
[Collection(E2ECollection.Name)]
public sealed class ProjectConnectionsTests : E2ETestBase
{
    private const string Team = E2ETestSignIn.TeamProjectId;
    private const string Payments = "e2e00000-0000-0000-0000-000000000062";

    public ProjectConnectionsTests(E2EFixture fixture) : base(fixture) { }

    [Fact]
    public async Task WithoutProjects_TheGlobalAdminAddsARepository_AndReadsNothingAboutProjects()
    {
        await Fixture.ConfigStore.DeleteProjectAsync(Team, CancellationToken.None);
        var form = new AddPipelinePageObject(Page, BaseUrl);

        await form.OpenFromPipelinesAsync();
        await AddPipelinePageObject.FillGitHubAsync(form.Part(AddPipelinePageObject.Repository), "acme", "storefront");

        await Assertions.Expect(form.NameInput).ToHaveValueAsync("storefront");
        var text = await Page.Locator(".cockpit-page").InnerTextAsync();
        Assert.DoesNotContain("project", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("global", text, StringComparison.OrdinalIgnoreCase);

        var templateId = await form.SaveAsync();

        await Assertions.Expect(Page.Locator("h1")).ToContainTextAsync("storefront");
        var template = await StoredTemplateAsync(templateId);
        var connections = await StoredConnectionsAsync(template);
        Assert.Equal(3, connections.Count);
        Assert.All(connections, c => Assert.Null(c.OwnerProjectId));
        Assert.True(Fixture.IssueProvider.EnsureAgentLabelsCallCount > 0, "The form creates the agent labels");

        var settings = new SettingsPage(Page, BaseUrl);
        await settings.NavigateAsync();
        await settings.SelectTreeNodeAsync("Repositories");
        await Assertions.Expect(Card("storefront")).ToBeVisibleAsync();
        await Assertions.Expect(Page.Locator("[data-testid='connection-scope']")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task AProjectAdmin_AddsABrainAndARepository_AndTheRunUsesThem()
    {
        await Fixture.SeedRoutedProfileAsync(new AgentProfile
        {
            Id = "profile-e2e",
            DisplayName = "E2E Agent Profile",
            JobTemplate = E2ERouting.Key("e2e"),
        });
        Fixture.IssueProvider.Issues.Add(new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "62",
            Title = "Show the delivery date",
            Description = "## Requirements\nShow it\n\n## Acceptance Criteria\n- [ ] It is shown",
            Labels = ["agent:next"],
        });
        await using var agent = new FakeAgentClient("fake-agent-62", "e2e");
        await agent.ConnectAsync(AgentHubUrl, Fixture.ApiKey);
        await SignInAsTeamAdminAsync();

        // A brain of the project, on its Pipelines tab. On GitLab: a run gets its access token as it is, while a GitHub key
        // is first exchanged at GitHub.
        var project = new ProjectDetailPage(Page, BaseUrl);
        await project.NavigateAsync(Team);
        await project.SelectTabAsync("Pipelines");
        var connection = await project.AddConnectionAsync("Brain", "Team brain");
        await AddPipelinePageObject.FillGitLabAsync(connection, "7");
        await connection.Locator("button.btn-save").ClickAsync();
        await Assertions.Expect(project.ConnectionRow("Team brain")).ToContainTextAsync("Not used");

        // The pipeline, with that brain
        await Page.ClickAsync("[data-testid='add-pipeline']");
        var form = new AddPipelinePageObject(Page, BaseUrl);
        await form.WaitForFormAsync();
        await AddPipelinePageObject.FillGitLabAsync(form.Part(AddPipelinePageObject.Repository), "42");
        await form.NameInput.FillAsync("storefront");
        await form.BrainSelect.SelectOptionAsync(new SelectOptionValue { Label = "Team brain" });
        await Assertions.Expect(form.Part(AddPipelinePageObject.Work)).ToContainTextAsync("This is a project brain, only this project can use it.");
        var template = await StoredTemplateAsync(await form.SaveAsync());
        var connections = await StoredConnectionsAsync(template);
        Assert.Equal(4, connections.Count);
        Assert.All(connections, c => Assert.Equal(Team, c.OwnerProjectId));

        // Its run starts and uses the brain
        var pipelines = new AgentCodingPage(Page, BaseUrl);
        await pipelines.NavigateAsync();
        await pipelines.SelectTemplateAsync("storefront");
        await pipelines.ClickBrowseIssuesAsync();
        await pipelines.SelectIssueAsync("62");
        await pipelines.ClickStartPipelineAsync();
        await Assertions.Expect(Page.Locator(".settings-status").First).ToContainTextAsync("Queued #62");
        var assignment = await agent.JobAssigned.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("62", assignment.IssueIdentifier);
        Assert.Equal(template.RepoProviderId, assignment.RepoProviderConfigId);
        Assert.Equal(template.BrainProviderId, assignment.BrainProviderConfigId);
        await agent.AcceptAndCompleteJobAsync(assignment.JobId);
        var run = await WaitForHistoryAsync(r => r.IssueIdentifier == "62");
        Assert.Equal(PipelineStep.Completed, run.FinalStep);
        Assert.Equal(Team, run.ProjectId);
    }

    [Fact]
    public async Task AProjectAdmin_FindsNoWayToTheConnectionsOfAnotherProject()
    {
        await SeedProjectAsync(Payments, "Payments");
        await SeedRepositoryAsync(Payments, "payments");
        await SaveConnectionAsync("payments-brain", ProviderKind.Repository, Payments, RepositoryRole.Brain);
        await SignInAsTeamAdminAsync();

        // Not in the form: neither foreign nor global repositories and trackers, only the brains
        var form = new AddPipelinePageObject(Page, BaseUrl);
        await form.NavigateAsync(Team);
        await form.ChooseAsync(AddPipelinePageObject.Tracker, "Another connection");
        await form.ChooseAsync(AddPipelinePageObject.Ci, "Another connection");
        foreach (var part in new[] { AddPipelinePageObject.Repository, AddPipelinePageObject.Tracker, AddPipelinePageObject.Ci })
        {
            await Assertions.Expect(form.ProviderOf(part)).ToBeVisibleAsync();
            await Assertions.Expect(form.ExistingOf(part)).ToHaveCountAsync(0); // no list, as there is nothing to choose
        }
        Assert.Equal(["None"], await AddPipelinePageObject.OptionsAsync(form.BrainSelect));

        // Not on the Pipelines tab
        var project = new ProjectDetailPage(Page, BaseUrl);
        await project.NavigateAsync(Team);
        await project.SelectTabAsync("Pipelines");
        await Assertions.Expect(Page.Locator("[data-testid='connection-row']")).ToHaveCountAsync(0);

        // Not on the pages of the other project, nor in the answers of the API
        foreach (var path in new[] { $"projects/{Payments}?tab=pipelines", $"projects/{Payments}/pipelines/new" })
        {
            await Page.GotoCockpitPageAsync($"{BaseUrl}/{path}");
            await Assertions.Expect(Page.Locator("[data-testid='project-not-found']")).ToBeVisibleAsync();
        }
        var own = await ConnectionsAnswerAsync(Team);
        Assert.Equal(200, own.Status);
        Assert.DoesNotContain("payments", await own.TextAsync());
        var foreign = await ConnectionsAnswerAsync(Payments);
        Assert.True(foreign.Status is 403 or 404, $"The connections of another project answered {foreign.Status}");
    }

    [Fact]
    public async Task TheGlobalAdminMovesARepository_AndItsConnectionsFollow()
    {
        await SeedProjectAsync(Payments, "Payments");
        await SeedRepositoryAsync(Team, "storefront");
        var project = new ProjectDetailPage(Page, BaseUrl);
        await project.NavigateAsync(Team);
        await project.SelectTabAsync("Pipelines");

        await project.MoveTemplateAsync("storefront", Payments);
        await Assertions.Expect(project.Status).ToContainTextAsync("Moved \"storefront\" to Payments.");

        var settings = new SettingsPage(Page, BaseUrl);
        await settings.NavigateAsync();
        foreach (var (section, connection) in new[] { ("Repositories", "storefront-repo"), ("Issue trackers", "storefront-issues") })
        {
            await settings.SelectTreeNodeAsync(section);
            await Assertions.Expect(Card(connection)).ToHaveCountAsync(0); // Settings lists the global ones first
            await Page.CheckAsync("[data-testid='show-project-connections']");
            await Assertions.Expect(Card(connection).Locator("[data-testid='connection-scope']")).ToHaveValueAsync(Payments);
        }
    }

    [Fact]
    public async Task ARepositoryOnGitLab_WithTrackerAndCiOnGitHub()
    {
        var form = new AddPipelinePageObject(Page, BaseUrl);
        await form.NavigateAsync(Team);
        await AddPipelinePageObject.FillGitLabAsync(form.Part(AddPipelinePageObject.Repository), "42");
        await Page.SelectOptionAsync("[data-testid='managed-by']", new SelectOptionValue { Label = "E2E Team" });
        await form.ChooseAsync(AddPipelinePageObject.Tracker, "Another connection");
        await AddPipelinePageObject.FillGitHubAsync(form.Part(AddPipelinePageObject.Tracker), "acme", "storefront");
        await Assertions.Expect(form.Part(AddPipelinePageObject.Tracker).Locator("[data-testid='mixed-providers']")).ToBeVisibleAsync();
        await form.ChooseAsync(AddPipelinePageObject.Ci, "Another connection");
        await AddPipelinePageObject.FillGitHubAsync(form.Part(AddPipelinePageObject.Ci), "acme", "storefront");
        await form.NameInput.FillAsync("Mixed");

        var template = await StoredTemplateAsync(await form.SaveAsync());

        var connections = await StoredConnectionsAsync(template);
        Assert.Equal("GitLab", connections.Single(c => c.Kind == ProviderKind.Repository).ProviderType);
        Assert.Equal("GitHub", connections.Single(c => c.Kind == ProviderKind.Issue).ProviderType);
        Assert.Equal("GitHub", connections.Single(c => c.Kind == ProviderKind.Pipeline).ProviderType);
        Assert.All(connections, c => Assert.Equal(Team, c.OwnerProjectId));
    }

    private Task SignInAsTeamAdminAsync() => E2ETestSignIn.SignInAsync(Page, BaseUrl, "dana", E2ETestSignIn.TeamAdminGroup);

    /// <summary>What the API answers this user, asked as the web client asks it.</summary>
    private Task<IAPIResponse> ConnectionsAnswerAsync(string projectId) => Page.APIRequest.GetAsync(
        $"{BaseUrl}/api/ui/settings/projects/{projectId}/connections", new() { Headers = [new(BffHttpHandler.CsrfHeader, "1")] });

    /// <summary>The row of a connection in Settings → Connections.</summary>
    private ILocator Card(string name) => Page.Locator($".provider-card:has(strong:text-is('{name}'))");

    private Task SeedProjectAsync(string id, string name) =>
        Fixture.ConfigStore.SaveProjectAsync(new PipelineProject { Id = id, Name = name, Enabled = true }, CancellationToken.None);

    /// <summary>A repository on connections of the project, named after it: "{name}-repo" and "{name}-issues".</summary>
    private async Task SeedRepositoryAsync(string projectId, string name)
    {
        await SaveConnectionAsync($"{name}-repo", ProviderKind.Repository, projectId);
        await SaveConnectionAsync($"{name}-issues", ProviderKind.Issue, projectId);
        await Fixture.ConfigStore.SaveTemplateAsync(projectId, new PipelineJobTemplate
        {
            Id = $"template-{name}", Name = name, RepoProviderId = $"{name}-repo", IssueProviderId = $"{name}-issues", Enabled = true,
        }, CancellationToken.None);
    }

    private Task SaveConnectionAsync(string id, ProviderKind kind, string owner, RepositoryRole role = RepositoryRole.Work) =>
        Fixture.ConfigStore.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = id, Kind = kind, RepositoryRole = role, ProviderType = "GitHub", DisplayName = id, OwnerProjectId = owner,
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = id },
        }, CancellationToken.None);

    private async Task<PipelineJobTemplate> StoredTemplateAsync(string id) =>
        (await Fixture.ConfigStore.LoadAllTemplatesAsync(CancellationToken.None)).Single(t => t.Id == id);

    private async Task<List<ProviderConfig>> StoredConnectionsAsync(PipelineJobTemplate template)
    {
        var named = new[] { template.RepoProviderId, template.IssueProviderId, template.PipelineProviderId, template.BrainProviderId };
        var stored = new List<ProviderConfig>();
        foreach (var kind in new[] { ProviderKind.Repository, ProviderKind.Issue, ProviderKind.Pipeline })
            stored.AddRange((await Fixture.ConfigStore.LoadProviderConfigsAsync(kind, CancellationToken.None)).Where(c => named.Contains(c.Id)));
        return stored;
    }
}
