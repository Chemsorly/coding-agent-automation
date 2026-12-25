using System.Reflection;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The connection form that the issue, repository and pipeline sections share: what each one saves, what it sends to
/// fetch repositories, and that nothing from one connection's form reaches another's.
/// </summary>
public class ProviderSectionFormTests : BunitContext
{
    private const string GitHub = ProviderTypes.GitHub;
    private const string GitLab = ProviderTypes.GitLab;
    private const string GitHubUrl = "https://ghe.example.com/api/v3";
    private const string GitLabUrl = "https://gitlab.example.com";
    private static readonly UiRepository Picked = new("acme/picked", "acme", "picked");

    private readonly Mock<IUiProviderClient> _client = new();
    private readonly List<ProviderConfig> _saved = [];
    private readonly List<ProviderConfig> _notified = [];
    private readonly List<(string Message, bool IsError)> _statuses = [];

    public ProviderSectionFormTests()
    {
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProviderCheck(true, "Connected"));
        _client.Setup(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProviderCheck(true, "Actions readable"));
        _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback<ProviderConfig, CancellationToken>((config, _) => _saved.Add(config))
            .Returns(Task.CompletedTask);
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Picked]);
    }

    public static TheoryData<ProviderKind> Sections => new() { ProviderKind.Issue, ProviderKind.Repository, ProviderKind.Pipeline };

    // ── A fetched repository stays with its connection ────────────────────

    [Theory, MemberData(nameof(Sections))]
    public async Task ThePickedRepository_IsSavedOnItsConnection(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);
        await Fetch(cut);
        Pick(cut, Picked.FullName);

        await Save(cut);

        var saved = Assert.Single(_saved);
        Assert.Equal("acme", saved.Settings[ProviderSettingKeys.Owner]);
        Assert.Equal("picked", saved.Settings[ProviderSettingKeys.Repo]);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task ARepositoryPickedForOneConnection_IsNotSavedOnAnother(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"), Connection(kind, GitHub, "b"));
        Edit(cut, 0);
        await Fetch(cut);
        Pick(cut, Picked.FullName);

        Edit(cut, 1);
        await Save(cut);

        AssertStoredRepositoryOfB(Assert.Single(_saved));
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task ARepositoryPickedForOneConnection_IsForgottenByEdit(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"), Connection(kind, GitHub, "b"));
        Edit(cut, 0);
        await Fetch(cut);
        Pick(cut, Picked.FullName);

        // The other connection's list holds the same repository: a kept selection would apply to it.
        Edit(cut, 1);
        await Fetch(cut);
        await Save(cut);

        AssertStoredRepositoryOfB(Assert.Single(_saved));
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task Edit_ClearsTheFetchedListAndTheMessage(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"), Connection(kind, GitHub, "b"));
        Edit(cut, 0);
        await Fetch(cut);
        Assert.Equal("Credentials valid — 1 repositories found", Assert.Single(FormMessages(cut)).TextContent);

        Edit(cut, 1);

        Assert.Empty(FormMessages(cut));
        Assert.Equal("owner-b", Value(cut, "Owner"));
        Assert.Equal("repo-b", Value(cut, "Repository"));
    }

    // ── What each section saves ───────────────────────────────────────────

    [Theory]
    [InlineData(ProviderKind.Issue, GitHub)]
    [InlineData(ProviderKind.Issue, GitLab)]
    [InlineData(ProviderKind.Repository, GitHub)]
    [InlineData(ProviderKind.Repository, GitLab)]
    [InlineData(ProviderKind.Pipeline, GitHub)]
    [InlineData(ProviderKind.Pipeline, GitLab)]
    public async Task SavingAnUneditedConnection_KeepsWhatWasStored(ProviderKind kind, string platform)
    {
        var role = kind == ProviderKind.Repository ? RepositoryRole.Brain : RepositoryRole.Work;
        var stored = Connection(kind, platform, "a", role);
        var cut = RenderSection(kind, stored);
        Edit(cut, 0);

        await Save(cut);

        var saved = Assert.Single(_saved);
        Assert.Equal("a", saved.Id);
        Assert.Equal(platform, saved.ProviderType);
        Assert.Equal("Connection a", saved.DisplayName);
        Assert.Equal(role, saved.RepositoryRole);
        Assert.Equal(stored.Settings, saved.Settings);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task SavingAGitHubConnection_StoresEveryField(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);
        Type(cut, "Display Name", "Renamed");
        Type(cut, "API URL", "https://other.example.com/api/v3");
        Type(cut, "Client ID", "Iv1.new");
        Type(cut, "Installation ID", "789");
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("new-pem", "app.pem"));
        Type(cut, "Owner", "new-owner");
        Type(cut, "Repository", "new-repo");
        if (kind == ProviderKind.Repository)
        {
            Change(cut, "Base Branch", "release/2");
            Change(cut, "Repository Role", nameof(RepositoryRole.Brain));
        }

        await Save(cut);

        var expected = new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://other.example.com/api/v3",
            [ProviderSettingKeys.ClientId] = "Iv1.new",
            [ProviderSettingKeys.InstallationId] = "789",
            [ProviderSettingKeys.PrivateKeyBase64] = Convert.ToBase64String(Encoding.UTF8.GetBytes("new-pem")),
            [ProviderSettingKeys.Owner] = "new-owner",
            [ProviderSettingKeys.Repo] = "new-repo"
        };
        if (kind == ProviderKind.Repository)
            expected[ProviderSettingKeys.BaseBranch] = "release/2";
        AssertSaved(kind, GitHub, expected);
        _client.Verify(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()),
            kind == ProviderKind.Pipeline ? Times.Once() : Times.Never());
        _client.Verify(c => c.CheckActionsAccessAsync(_saved[0], It.IsAny<CancellationToken>()),
            kind == ProviderKind.Pipeline ? Times.Once() : Times.Never());
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task SavingAGitLabConnection_StoresEveryField(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitLab, "a"));
        Edit(cut, 0);
        Type(cut, "Display Name", "Renamed");
        Type(cut, "API URL", "https://other.example.com");
        Type(cut, "Access Token", "glpat-new");
        Type(cut, "Project ID", "77");
        if (kind == ProviderKind.Repository)
        {
            Type(cut, "Base Branch", "release/2");
            Change(cut, "Repository Role", nameof(RepositoryRole.Brain));
        }

        await Save(cut);

        var expected = new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://other.example.com",
            [ProviderSettingKeys.AccessToken] = "glpat-new",
            [ProviderSettingKeys.ProjectId] = "77"
        };
        if (kind == ProviderKind.Repository)
            expected[ProviderSettingKeys.BaseBranch] = "release/2";
        AssertSaved(kind, GitLab, expected);
        _client.Verify(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task SavingAGitLabConnection_WithBlankDefaults_StoresTheDefaults(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitLab, "a"));
        Edit(cut, 0);
        Type(cut, "API URL", "  ");
        if (kind == ProviderKind.Repository)
            Type(cut, "Base Branch", "  ");

        await Save(cut);

        var saved = Assert.Single(_saved);
        Assert.Equal(ProviderSettingKeys.DefaultGitLabApiUrl, saved.Settings[ProviderSettingKeys.ApiUrl]);
        if (kind == ProviderKind.Repository)
            Assert.Equal("main", saved.Settings[ProviderSettingKeys.BaseBranch]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SavingAGitHubRepository_WithABlankBaseBranch_StoresTheDefault(string typed)
    {
        var cut = RenderSection(ProviderKind.Repository, Connection(ProviderKind.Repository, GitHub, "a"));
        Edit(cut, 0);
        Change(cut, "Base Branch", typed);

        await Save(cut);

        Assert.Equal("main", Assert.Single(_saved).Settings[ProviderSettingKeys.BaseBranch]);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task AddingAfterAnEdit_StoresANewConnection(ProviderKind kind)
    {
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);
        cut.Find(".btn-cancel").Click();

        cut.Find(".btn-add").Click();
        Type(cut, "Display Name", "New");
        Type(cut, "Client ID", "Iv1.new");
        Type(cut, "Installation ID", "789");
        Type(cut, "Owner", "new-owner");
        Type(cut, "Repository", "new-repo");
        await Save(cut);

        var saved = Assert.Single(_saved);
        Assert.NotEqual("a", saved.Id);
        Assert.True(Guid.TryParse(saved.Id, out _));
        Assert.Equal(kind, saved.Kind);
        Assert.Equal(RepositoryRole.Work, saved.RepositoryRole);
        Assert.Equal(ProviderSettingKeys.DefaultApiUrl, saved.Settings[ProviderSettingKeys.ApiUrl]);
        if (kind == ProviderKind.Repository)
            Assert.Equal("main", saved.Settings[ProviderSettingKeys.BaseBranch]);
    }

    // ── What a fetch sends and shows ──────────────────────────────────────

    [Theory, MemberData(nameof(Sections))]
    public async Task FetchingRepositories_SendsTheCredentialsOfThisConnectionOnly(ProviderKind kind)
    {
        ProviderConfig? draft = null;
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback<ProviderConfig, CancellationToken>((config, _) => draft = config)
            .ReturnsAsync([Picked]);
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);

        await Fetch(cut);

        Assert.NotNull(draft);
        Assert.Equal("a", draft.Id);
        Assert.Equal(kind, draft.Kind);
        Assert.Equal(GitHub, draft.ProviderType);
        Assert.Equal(new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = GitHubUrl,
            [ProviderSettingKeys.ClientId] = "Iv1.a",
            [ProviderSettingKeys.InstallationId] = "456",
            [ProviderSettingKeys.PrivateKeyBase64] = "****"
        }, draft.Settings);
        var message = Assert.Single(FormMessages(cut));
        Assert.Equal("Credentials valid — 1 repositories found", message.TextContent);
        Assert.Contains("status-success", message.ClassName);
    }

    [Fact]
    public async Task AFetchInProgress_ClearsTheMessage_AndDisablesTheButton()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"));
        Edit(cut, 0);
        Type(cut, "Display Name", "");
        await Save(cut);
        Assert.Single(FormMessages(cut));

        var fetch = Fetch(cut);

        Assert.Empty(FormMessages(cut));
        Assert.Equal("Loading...", FetchButton(cut).TextContent.Trim());
        Assert.True(FetchButton(cut).HasAttribute("disabled"));
        pending.SetResult([Picked]);
        await fetch;
        Assert.False(FetchButton(cut).HasAttribute("disabled"));
    }

    public static TheoryData<ProviderKind, Exception, string> FetchFailures()
    {
        var failures = new TheoryData<ProviderKind, Exception, string>();
        foreach (var kind in new[] { ProviderKind.Issue, ProviderKind.Repository, ProviderKind.Pipeline })
        {
            failures.Add(kind, new InvalidOperationException("Installation 456 not found"), "Installation 456 not found");
            failures.Add(kind, new HttpRequestException("boom"), "Failed to fetch repositories: boom");
            failures.Add(kind, new JsonException("bad JSON"), "Failed to fetch repositories: bad JSON");
            // The client's own timeout: a cancellation nobody asked for, so it is a failed request.
            failures.Add(kind, new TaskCanceledException("timed out"), "Failed to fetch repositories: timed out");
        }

        return failures;
    }

    [Theory, MemberData(nameof(FetchFailures))]
    public async Task AFailedFetch_ShowsWhy(ProviderKind kind, Exception failure, string shown)
    {
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);

        await Fetch(cut);

        AssertError(cut, shown);
        Assert.False(FetchButton(cut).HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(ProviderSettingKeys.ClientId, "", "Enter Client ID, Installation ID, and Private Key first.")]
    [InlineData(ProviderSettingKeys.InstallationId, "", "Enter Client ID, Installation ID, and Private Key first.")]
    [InlineData(ProviderSettingKeys.PrivateKeyBase64, "", "Enter Client ID, Installation ID, and Private Key first.")]
    [InlineData(ProviderSettingKeys.InstallationId, "abc", "Installation ID must be a valid number.")]
    public async Task FetchingWithoutUsableCredentials_IsRefused(string setting, string value, string shown)
    {
        var connection = Connection(ProviderKind.Repository, GitHub, "a");
        connection.Settings[setting] = value;
        var cut = RenderSection(ProviderKind.Repository, connection);
        Edit(cut, 0);

        await Fetch(cut);

        AssertError(cut, shown);
        _client.Verify(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── What a save refuses and shows ─────────────────────────────────────

    [Theory]
    [InlineData(GitHub, "Display Name", " ", "Display Name is required.")]
    [InlineData(GitHub, "Owner", "", "Owner and Repository are required.")]
    [InlineData(GitHub, "Repository", "", "Owner and Repository are required.")]
    [InlineData(GitHub, "Installation ID", "abc", "Installation ID must be a valid number.")]
    [InlineData(GitLab, "Display Name", " ", "Display Name is required.")]
    [InlineData(GitLab, "Access Token", " ", "Access Token is required.")]
    [InlineData(GitLab, "Project ID", " ", "Project ID is required.")]
    public async Task SavingAnIncompleteForm_IsRefused(string platform, string field, string value, string shown)
    {
        var cut = RenderSection(ProviderKind.Repository, Connection(ProviderKind.Repository, platform, "a"));
        Edit(cut, 0);
        Type(cut, field, value);

        await Save(cut);

        AssertError(cut, shown);
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));
        _client.Verify(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(_saved);
    }

    public static TheoryData<ProviderKind, string, Exception> SaveFailures()
    {
        var failures = new TheoryData<ProviderKind, string, Exception>();
        foreach (var kind in new[] { ProviderKind.Issue, ProviderKind.Repository, ProviderKind.Pipeline })
            foreach (var platform in new[] { GitHub, GitLab })
            {
                failures.Add(kind, platform, new InvalidOperationException("boom"));
                failures.Add(kind, platform, new TaskCanceledException("timed out"));
            }

        return failures;
    }

    [Theory, MemberData(nameof(SaveFailures))]
    public async Task AFailedSave_ShowsWhy_AndKeepsTheForm(ProviderKind kind, string platform, Exception failure)
    {
        _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var cut = RenderSection(kind, Connection(kind, platform, "a"));
        Edit(cut, 0);

        await Save(cut);

        AssertError(cut, $"Failed to save: {failure.Message}");
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));
        Assert.Empty(_notified);
        Assert.Empty(_statuses);
    }

    [Theory]
    [InlineData(GitHub, "Validating GitHub App credentials...")]
    [InlineData(GitLab, "Validating GitLab credentials...")]
    public async Task ASaveInProgress_SaysWhatItChecks(string platform, string shown)
    {
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, platform, "a"));
        Edit(cut, 0);

        var save = Save(cut);

        var message = Assert.Single(FormMessages(cut));
        Assert.Equal(shown, message.TextContent);
        Assert.Contains("status-success", message.ClassName);
        Assert.True(cut.Find(".btn-save").HasAttribute("disabled"));
        pending.SetResult(new UiProviderCheck(true, "Connected"));
        await save;
    }

    [Fact]
    public async Task AGitLabSaveInProgress_ShowsTheCheckResult()
    {
        var pending = new TaskCompletionSource();
        _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitLab, "a"));
        Edit(cut, 0);

        var save = Save(cut);

        Assert.Equal("Connected", Assert.Single(FormMessages(cut)).TextContent);
        pending.SetResult();
        await save;
        Assert.Empty(cut.FindAll(".provider-form"));
    }

    [Fact]
    public async Task ThePipelineSave_SaysThatItChecksTheActionsAccess()
    {
        var check = new TaskCompletionSource<UiProviderCheck>();
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(check.Task);
        _client.Setup(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Pipeline, Connection(ProviderKind.Pipeline, GitHub, "a"));
        Edit(cut, 0);

        var save = Save(cut);
        check.SetResult(new UiProviderCheck(true, "Connected"));

        // The click's own render is over by now, so only a render the save asks for shows this.
        cut.WaitForAssertion(() =>
            Assert.Equal("Checking Actions access...", Assert.Single(FormMessages(cut)).TextContent));
        pending.SetResult(new UiProviderCheck(true, "Actions readable"));
        await save;
        Assert.Single(_saved);
    }

    [Fact]
    public async Task ChangingThePlatform_ClearsTheMessage()
    {
        var cut = RenderSection(ProviderKind.Pipeline, Connection(ProviderKind.Pipeline, GitHub, "a"));
        Edit(cut, 0);
        Type(cut, "Display Name", "");
        await Save(cut);
        Assert.Single(FormMessages(cut));

        Change(cut, "Platform", GitLab);

        Assert.Empty(FormMessages(cut));
        Assert.Equal("", Value(cut, "Project ID"));
    }

    [Fact]
    public async Task ADeleteThatIsCancelled_ReportsNothing()
    {
        var calls = 0;
        var cut = RenderSection(ProviderKind.Repository,
            EventCallback.Factory.Create<string>(this, _ =>
            {
                calls++;
                throw new OperationCanceledException();
            }),
            Connection(ProviderKind.Repository, GitHub, "a"));
        cut.Find(".provider-card .btn-delete").Click();

        await cut.Find(".agent-detail-confirm .btn-delete").ClickAsync(new MouseEventArgs());

        Assert.Equal(1, calls);
        Assert.Empty(_statuses);
        Assert.Empty(cut.FindAll(".agent-detail-confirm"));
    }

    // ── Leaving the section ───────────────────────────────────────────────

    [Theory]
    [InlineData(ProviderKind.Issue, GitHub, "check")]
    [InlineData(ProviderKind.Issue, GitHub, "save")]
    [InlineData(ProviderKind.Issue, GitLab, "check")]
    [InlineData(ProviderKind.Issue, GitLab, "save")]
    [InlineData(ProviderKind.Issue, GitHub, "fetch")]
    [InlineData(ProviderKind.Repository, GitHub, "check")]
    [InlineData(ProviderKind.Repository, GitHub, "save")]
    [InlineData(ProviderKind.Repository, GitLab, "check")]
    [InlineData(ProviderKind.Repository, GitLab, "save")]
    [InlineData(ProviderKind.Repository, GitHub, "fetch")]
    [InlineData(ProviderKind.Pipeline, GitHub, "check")]
    [InlineData(ProviderKind.Pipeline, GitHub, "actions")]
    [InlineData(ProviderKind.Pipeline, GitHub, "save")]
    [InlineData(ProviderKind.Pipeline, GitLab, "check")]
    [InlineData(ProviderKind.Pipeline, GitLab, "save")]
    [InlineData(ProviderKind.Pipeline, GitHub, "fetch")]
    public async Task LeavingTheSection_CancelsThePendingCall(ProviderKind kind, string platform, string call)
    {
        var token = Hold(call);
        var cut = RenderSection(kind, Connection(kind, platform, "a"));
        Edit(cut, 0);
        _ = call == "fetch" ? Fetch(cut) : Save(cut);
        Assert.False(token().IsCancellationRequested);

        await DisposeComponentsAsync();

        Assert.True(token().IsCancellationRequested);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task ASaveCancelledByLeavingTheSection_ReportsNothing(ProviderKind kind)
    {
        var pending = new TaskCompletionSource();
        _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"), Connection(kind, GitHub, "b"));
        Edit(cut, 0);
        var save = Save(cut);
        // With another form open, a failure of this save would be reported as a status.
        Edit(cut, 1);

        await DisposeComponentsAsync();
        pending.SetCanceled();
        await save;

        Assert.Empty(_statuses);
        Assert.Empty(_notified);
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task AFetchCancelledByLeavingTheSection_IsIgnored(ProviderKind kind)
    {
        var pending = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"));
        Edit(cut, 0);
        var fetch = Fetch(cut);
        var section = Assert.IsAssignableFrom<ProviderSectionBase>(cut.Instance.Instance);

        await DisposeComponentsAsync();
        pending.SetCanceled();

        await fetch;
        // A disposed section renders nothing, so the failure it must not record is read from the field.
        var message = typeof(ProviderSectionBase)
            .GetField("_validationMessage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(message.GetValue(section));
    }

    // ── A call that ends after another form was opened ────────────────────

    [Theory]
    [InlineData("found", new[] { 1 })]
    [InlineData("refused", new[] { 1 })]
    [InlineData("failed", new[] { 1 })]
    [InlineData("found", new[] { 1, 0 })]
    public async Task AFetchThatEndsAfterAnotherFormOpened_LeavesItAlone(string outcome, int[] opened)
    {
        var pending = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"), Connection(ProviderKind.Issue, GitHub, "b"));
        Edit(cut, 0);
        var fetch = Fetch(cut);
        foreach (var index in opened)
            Edit(cut, index);
        Assert.Equal("Fetch Repos", FetchButton(cut).TextContent.Trim());
        Assert.False(FetchButton(cut).HasAttribute("disabled"));

        if (outcome == "found")
            pending.SetResult([Picked]);
        else
            pending.SetException(outcome == "refused" ? new InvalidOperationException("No access") : new HttpRequestException("boom"));
        await fetch;

        Assert.Empty(FormMessages(cut));
        Assert.Equal(opened[^1] == 1 ? "owner-b" : "owner-a", Value(cut, "Owner"));
    }

    [Fact]
    public async Task AnEarlierFetchThatEnds_DoesNotEndTheLaterOne()
    {
        var first = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        var second = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        _client.SetupSequence(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(first.Task)
            .Returns(second.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"), Connection(ProviderKind.Issue, GitHub, "b"));
        Edit(cut, 0);
        var earlier = Fetch(cut);
        Edit(cut, 1);
        var later = Fetch(cut);

        first.SetResult([Picked]);
        await earlier;

        Assert.Equal("Loading...", FetchButton(cut).TextContent.Trim());
        second.SetResult([new UiRepository("acme/other", "acme", "other")]);
        await later;
        Assert.Equal("Fetch Repos", FetchButton(cut).TextContent.Trim());
        Assert.Contains(cut.FindAll(".provider-form option"), o => o.TextContent == "acme/other");
        Assert.DoesNotContain(cut.FindAll(".provider-form option"), o => o.TextContent == Picked.FullName);
    }

    [Theory]
    [InlineData(GitHub)]
    [InlineData(GitLab)]
    public async Task ASaveThatEndsAfterAnotherFormOpened_SavesItsOwnConnection_AndKeepsTheFormOpen(string platform)
    {
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, platform, "a"), Connection(ProviderKind.Issue, platform, "b"));
        Edit(cut, 0);
        var save = Save(cut);
        Edit(cut, 1);
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));

        pending.SetResult(new UiProviderCheck(true, "Connected to a"));
        await save;

        Assert.Equal("a", Assert.Single(_saved).Id);
        Assert.Equal("a", Assert.Single(_notified).Id);
        Assert.Equal("Connection b", Value(cut, "Display Name"));
        Assert.Empty(FormMessages(cut));
        Assert.Empty(_statuses);
    }

    [Fact]
    public async Task AnEarlierSaveThatEnds_DoesNotEnableSaveForTheLaterOne()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        _client.SetupSequence(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns(first.Task)
            .Returns(second.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"), Connection(ProviderKind.Issue, GitHub, "b"));
        Edit(cut, 0);
        var earlier = Save(cut);
        Edit(cut, 1);
        var later = Save(cut);

        first.SetResult();
        await earlier;

        Assert.True(cut.Find(".btn-save").HasAttribute("disabled"));
        second.SetResult();
        await later;
        Assert.Empty(cut.FindAll(".provider-form"));
        Assert.Equal(["a", "b"], _notified.Select(c => c.Id));
    }

    [Theory, MemberData(nameof(Sections))]
    public async Task ReopeningAConnectionWhileItsSaveIsPending_KeepsSaveDisabled(ProviderKind kind)
    {
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        var cut = RenderSection(kind, Connection(kind, GitHub, "a"), Connection(kind, GitHub, "b"));
        Edit(cut, 0);
        var save = Save(cut);

        // By way of another connection, whose own Save stays enabled.
        Edit(cut, 1);
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));
        Edit(cut, 0);

        Assert.True(cut.Find(".btn-save").HasAttribute("disabled"));
        pending.SetResult(new UiProviderCheck(true, "Connected"));
        await save;
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AddingAgainWhileANewConnectionIsBeingSaved_KeepsSaveDisabled()
    {
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"));
        cut.Find(".btn-add").Click();
        Type(cut, "Display Name", "New");
        Type(cut, "Installation ID", "789");
        Type(cut, "Owner", "new-owner");
        Type(cut, "Repository", "new-repo");
        var save = Save(cut);
        cut.Find(".btn-cancel").Click();

        cut.Find(".btn-add").Click();

        Assert.True(cut.Find(".btn-save").HasAttribute("disabled"));
        // A stored connection is not held back by the pending new one.
        Edit(cut, 0);
        Assert.False(cut.Find(".btn-save").HasAttribute("disabled"));
        pending.SetResult(new UiProviderCheck(true, "Connected"));
        await save;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ASaveThatFailsAfterItsFormWasLeft_IsReportedAsAStatus(bool refused, bool cancelled)
    {
        var check = new TaskCompletionSource<UiProviderCheck>();
        var store = new TaskCompletionSource();
        if (refused)
            _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(check.Task);
        else
            _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(store.Task);
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"), Connection(ProviderKind.Issue, GitHub, "b"));
        Edit(cut, 0);
        var save = Save(cut);
        if (cancelled)
            cut.Find(".btn-cancel").Click();
        else
            Edit(cut, 1);

        if (refused)
            check.SetResult(new UiProviderCheck(false, "No access"));
        else
            store.SetException(new HttpRequestException("boom"));
        await save;

        var reason = refused ? "No access" : "Failed to save: boom";
        Assert.Equal([($"Connection a: {reason}", true)], _statuses);
        if (!cancelled)
        {
            Assert.Empty(FormMessages(cut));
            Assert.Equal("Connection b", Value(cut, "Display Name"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheActionsCheck_StillRunsForAFormThatWasLeft(bool allowed)
    {
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(pending.Task);
        _client.Setup(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProviderCheck(allowed, "No Actions: Read"));
        var cut = RenderSection(ProviderKind.Pipeline, Connection(ProviderKind.Pipeline, GitHub, "a"), Connection(ProviderKind.Pipeline, GitHub, "b"));
        Edit(cut, 0);
        var save = Save(cut);
        Edit(cut, 1);

        pending.SetResult(new UiProviderCheck(true, "Connected"));
        await save;

        _client.Verify(c => c.CheckActionsAccessAsync(It.Is<ProviderConfig>(d => d.Id == "a"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(allowed ? ["a"] : [], _saved.Select(c => c.Id));
        Assert.Equal(allowed ? [] : [("Connection a: No Actions: Read", true)], _statuses);
        Assert.Empty(FormMessages(cut));
        Assert.Equal("Connection b", Value(cut, "Display Name"));
    }

    // ── Create labels (issue section only) ────────────────────────────────

    [Fact]
    public async Task CreatingLabels_ThatTimesOut_ShowsTheFailure()
    {
        _client.Setup(c => c.InitializeAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timed out"));
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"));

        await cut.Find(".btn-initialize").ClickAsync(new MouseEventArgs());

        var status = cut.Find(".provider-card .settings-status");
        Assert.Equal("Initialization failed: timed out", status.TextContent.Trim());
        Assert.Contains("status-error", status.ClassName);
    }

    [Fact]
    public async Task LeavingTheSection_CancelsCreatingLabels()
    {
        var token = CancellationToken.None;
        var pending = new TaskCompletionSource<UiProviderCheck>();
        _client.Setup(c => c.InitializeAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderConfig _, CancellationToken ct) =>
            {
                token = ct;
                return pending.Task;
            });
        var cut = RenderSection(ProviderKind.Issue, Connection(ProviderKind.Issue, GitHub, "a"));
        var creating = cut.Find(".btn-initialize").ClickAsync(new MouseEventArgs());
        Assert.False(token.IsCancellationRequested);

        await DisposeComponentsAsync();
        Assert.True(token.IsCancellationRequested);
        pending.SetCanceled();

        await creating;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static ProviderConfig Connection(
        ProviderKind kind, string platform, string id, RepositoryRole role = RepositoryRole.Work)
    {
        var settings = platform == GitHub
            ? new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = GitHubUrl,
                [ProviderSettingKeys.ClientId] = $"Iv1.{id}",
                [ProviderSettingKeys.InstallationId] = "456",
                [ProviderSettingKeys.PrivateKeyBase64] = "****",
                [ProviderSettingKeys.Owner] = $"owner-{id}",
                [ProviderSettingKeys.Repo] = $"repo-{id}"
            }
            : new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = GitLabUrl,
                [ProviderSettingKeys.AccessToken] = "****",
                [ProviderSettingKeys.ProjectId] = "42"
            };
        if (kind == ProviderKind.Repository)
            settings[ProviderSettingKeys.BaseBranch] = "develop";

        return new ProviderConfig
        {
            Id = id,
            Kind = kind,
            ProviderType = platform,
            DisplayName = $"Connection {id}",
            RepositoryRole = role,
            Settings = settings
        };
    }

    private IRenderedComponent<DynamicComponent> RenderSection(ProviderKind kind, params ProviderConfig[] connections) =>
        RenderSection(kind, onDelete: default, connections);

    private IRenderedComponent<DynamicComponent> RenderSection(
        ProviderKind kind, EventCallback<string> onDelete, params ProviderConfig[] connections)
    {
        var section = kind switch
        {
            ProviderKind.Issue => typeof(IssueProviderSection),
            ProviderKind.Repository => typeof(RepoProviderSection),
            _ => typeof(PipelineProviderSection)
        };
        IDictionary<string, object> parameters = new Dictionary<string, object>
        {
            ["Providers"] = connections.ToList(),
            ["ProviderClient"] = _client.Object,
            ["OnDelete"] = onDelete,
            ["OnSaved"] = EventCallback.Factory.Create<ProviderConfig>(this, _notified.Add),
            ["OnShowStatus"] = EventCallback.Factory.Create<(string, bool)>(this, _statuses.Add)
        };
        return Render<DynamicComponent>(p => p.Add(c => c.Type, section).Add(c => c.Parameters, parameters));
    }

    /// <summary>Holds the named API call forever and returns the token it was given.</summary>
    private Func<CancellationToken> Hold(string call)
    {
        CancellationToken? token = null;

        Task<T> Pending<T>(CancellationToken ct)
        {
            token = ct;
            return new TaskCompletionSource<T>().Task;
        }

        switch (call)
        {
            case "check":
                _client.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
                    .Returns((ProviderConfig _, CancellationToken ct) => Pending<UiProviderCheck>(ct));
                break;
            case "actions":
                _client.Setup(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
                    .Returns((ProviderConfig _, CancellationToken ct) => Pending<UiProviderCheck>(ct));
                break;
            case "save":
                _client.Setup(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
                    .Returns((ProviderConfig _, CancellationToken ct) => Pending<bool>(ct));
                break;
            default:
                _client.Setup(c => c.ListRepositoriesAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
                    .Returns((ProviderConfig _, CancellationToken ct) => Pending<IReadOnlyList<UiRepository>>(ct));
                break;
        }

        return () => token ?? throw new InvalidOperationException($"The {call} call was not made.");
    }

    private static void Edit(IRenderedComponent<DynamicComponent> cut, int index) =>
        cut.FindAll(".provider-card .btn-edit")[index].Click();

    private static Task Save(IRenderedComponent<DynamicComponent> cut) =>
        cut.Find(".btn-save").ClickAsync(new MouseEventArgs());

    private static IElement FetchButton(IRenderedComponent<DynamicComponent> cut) =>
        cut.FindAll(".provider-form button").Single(b => b.TextContent.Trim() is "Fetch Repos" or "Loading...");

    private static Task Fetch(IRenderedComponent<DynamicComponent> cut) => FetchButton(cut).ClickAsync(new MouseEventArgs());

    private static void Pick(IRenderedComponent<DynamicComponent> cut, string fullName) =>
        Change(cut, "Repository", fullName);

    private static IElement Field(IRenderedComponent<DynamicComponent> cut, string label) =>
        cut.FindAll(".provider-form .form-group")
            .Single(group => group.QuerySelector("label")?.TextContent == label)
            .QuerySelector("input, select")!;

    private static string Value(IRenderedComponent<DynamicComponent> cut, string label) =>
        Field(cut, label).GetAttribute("value") ?? "";

    /// <summary>Types into a text input that binds on each keystroke.</summary>
    private static void Type(IRenderedComponent<DynamicComponent> cut, string label, string value)
    {
        var field = Field(cut, label);
        // The GitHub form's base branch is the one input that binds on change.
        if (field.HasAttribute("blazor:oninput"))
            field.Input(value);
        else
            field.Change(value);
    }

    private static void Change(IRenderedComponent<DynamicComponent> cut, string label, string value) =>
        Field(cut, label).Change(value);

    private static IReadOnlyList<IElement> FormMessages(IRenderedComponent<DynamicComponent> cut) =>
        cut.FindAll(".provider-form .settings-status");

    private static void AssertError(IRenderedComponent<DynamicComponent> cut, string shown)
    {
        var message = Assert.Single(FormMessages(cut));
        Assert.Equal(shown, message.TextContent);
        Assert.Contains("status-error", message.ClassName);
    }

    private static void AssertStoredRepositoryOfB(ProviderConfig saved)
    {
        Assert.Equal("b", saved.Id);
        Assert.Equal("owner-b", saved.Settings[ProviderSettingKeys.Owner]);
        Assert.Equal("repo-b", saved.Settings[ProviderSettingKeys.Repo]);
    }

    /// <summary>The one saved connection, field by field, and that the check, the caller and the form saw the same.</summary>
    private void AssertSaved(ProviderKind kind, string platform, Dictionary<string, string> settings)
    {
        var saved = Assert.Single(_saved);
        Assert.Equal("a", saved.Id);
        Assert.Equal(kind, saved.Kind);
        Assert.Equal(platform, saved.ProviderType);
        Assert.Equal("Renamed", saved.DisplayName);
        Assert.Equal(kind == ProviderKind.Repository ? RepositoryRole.Brain : RepositoryRole.Work, saved.RepositoryRole);
        Assert.Equal(settings, saved.Settings);
        _client.Verify(c => c.CheckAsync(saved, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Same(saved, Assert.Single(_notified));
    }
}
