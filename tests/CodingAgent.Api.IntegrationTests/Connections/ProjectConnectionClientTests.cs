using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;
using Moq;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// The web's <see cref="UiProjectConnectionClient"/> against the real API: it serializes with source-generated metadata, so
/// this checks every path, verb and payload, and that a refusal reaches the page.
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ProjectConnectionClientTests(ConnectionsApiFactory api)
{
    private sealed class FixedToken(string token) : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(token);
    }

    private UiProjectConnectionClient Client(string project) =>
        new(api.CreateClient(), new FixedToken(TestUserTokens.For(TestUserTokens.Scoped(project, AccessRole.Admin))));

    private static ProviderConfig Draft(string repo, ProviderKind kind = ProviderKind.Issue, string name = "Tracker") => new()
    {
        Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = name, Settings = ConnectionsApiFactory.GitHubSettings(repo, "entered-key")
    };

    private static string NewRepo() => $"repo-{Guid.NewGuid():N}";

    [Fact]
    public async Task AConnection_RoundTrips_FromAddToDelete()
    {
        var tracker = new Mock<IIssueProvider>();
        tracker.Setup(t => t.EnsureAgentLabelsAsync(It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        api.Providers.Setup(p => p.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(tracker.Object);
        var project = await api.ProjectAsync();
        var client = Client(project);
        var draft = Draft(NewRepo());

        (await client.CheckConnectionAsync(project, null, draft)).Should().Be(new UiProviderCheck(true, FakeConnectionChecker.Passed));
        var saved = await client.AddConnectionAsync(project, draft);
        var row = (await client.GetConnectionsAsync(project))!.Connections.Should().ContainSingle().Which;
        row.Connection.Id.Should().Be(saved.Id);
        row.Connection.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be("****");
        row.Connection.OwnerProjectId.Should().Be(project);

        (await client.CheckConnectionAsync(project, saved.Id, row.Connection)).Success.Should().BeTrue();
        (await client.ChangeConnectionAsync(project, saved.Id, Rename(row.Connection, "Renamed"))).Id.Should().Be(saved.Id);
        (await client.GetConnectionsAsync(project))!.Connections.Single().Connection.DisplayName.Should().Be("Renamed");
        (await client.EnsureAgentLabelsAsync(project, saved.Id)).Should().BeTrue();
        await client.SetEpicTrackerAsync(project, saved.Id);
        (await client.GetConnectionsAsync(project))!.EpicTrackerName.Should().Be("Renamed");

        var inUse = () => client.DeleteConnectionAsync(project, saved.Id);
        (await inUse.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("(epic tracker)");
        await client.SetEpicTrackerAsync(project, null);
        await client.DeleteConnectionAsync(project, saved.Id);
        (await client.GetConnectionsAsync(project))!.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task ARepository_RoundTrips_FromAddToRemove()
    {
        var project = await api.ProjectAsync();
        var client = Client(project);
        var brain = await api.ConnectionAsync(ProviderKind.Repository, role: RepositoryRole.Brain);

        var added = await client.AddRepositoryAsync(project, new UiAddRepositoryRequest
        {
            Name = "Api", Repository = new UiConnectionPart(null, false, Draft(NewRepo(), ProviderKind.Repository)),
            IssueTracker = new UiConnectionPart(null, true, null), StackLabels = ["dotnet"], CreateLabels = false
        });
        await client.SaveBindingAsync(project, added.TemplateId, new UiRepositoryBinding(brain.Id, true, null, ["blazor"], false));

        (await api.StoredTemplateAsync(added.TemplateId)).Should().BeEquivalentTo(
            new { Name = "Api", BrainProviderId = brain.Id, BrainReadOnly = true, RequiredLabels = new[] { "blazor" }, Enabled = false });
        await client.RemoveRepositoryAsync(project, added.TemplateId);
        (await api.StoredTemplateAsync(added.TemplateId)).Should().BeNull();
        (await client.GetConnectionsAsync(project))!.GlobalBrains.Should().Contain(new UiConnectionName(brain.Id, brain.DisplayName));
    }

    [Fact]
    public async Task ARefusedRepository_NamesItsPart()
    {
        var project = await api.ProjectAsync();
        var (repo, tracker) = (NewRepo(), NewRepo());
        api.Checker.Refuse(tracker, "The GitHub App has no write access to issues.");
        Task<UiAddedRepository> AddAsync(UiConnectionPart issues, string name) => Client(project).AddRepositoryAsync(project, new UiAddRepositoryRequest
        {
            Name = name, Repository = new UiConnectionPart(null, false, Draft(repo, ProviderKind.Repository)), IssueTracker = issues
        });

        var refused = await FluentActions.Awaiting(() => AddAsync(new UiConnectionPart(null, false, Draft(tracker)), "Api")).Should().ThrowAsync<RepositoryRefusedException>();
        (refused.Which.Part, refused.Which.Message).Should().Be((UiRepositoryPart.IssueTracker, "The GitHub App has no write access to issues."));
        var whole = await FluentActions.Awaiting(() => AddAsync(new UiConnectionPart(null, true, null), "")).Should().ThrowAsync<RepositoryRefusedException>();
        (whole.Which.Part, whole.Which.Message).Should().Be(((UiRepositoryPart?)null, "Name is required."));
        (await FluentActions.Awaiting(() => AddAsync(new UiConnectionPart(Guid.NewGuid().ToString(), false, null), "Api")).Should().ThrowAsync<InvalidOperationException>())
            .Which.Should().NotBeOfType<RepositoryRefusedException>("a connection that does not exist answers 404");
    }

    [Fact]
    public async Task TheRepositoriesOfAnApp_AndAMissingProject()
    {
        var project = await api.ProjectAsync();

        (await Client(project).ListRepositoriesAsync(project, Draft("any", ProviderKind.Repository))).Select(r => r.FullName).Should().Equal("acme/web", "acme/api");
        var gone = Guid.NewGuid().ToString();
        (await Client(gone).GetConnectionsAsync(gone)).Should().BeNull();
    }

    [Fact]
    public async Task TheOwner_ChangesThroughTheSettingsClient()
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Issue);
        var settings = new UiProviderClient(api.CreateClient(), new FixedToken(TestUserTokens.For(TestUserTokens.Global(AccessRole.Admin))));

        await settings.SetOwnerAsync([connection.Id], project);
        (await settings.GetProviderConfigsAsync(ProviderKind.Issue)).Single(c => c.Id == connection.Id).OwnerProjectId.Should().Be(project);
        await settings.SetOwnerAsync([connection.Id], null);
        (await api.StoredAsync(connection.Id))!.OwnerProjectId.Should().BeNull();
    }

    private static ProviderConfig Rename(ProviderConfig c, string name) =>
        new() { Id = c.Id, Kind = c.Kind, ProviderType = c.ProviderType, RepositoryRole = c.RepositoryRole, DisplayName = name, Settings = c.Settings };
}
