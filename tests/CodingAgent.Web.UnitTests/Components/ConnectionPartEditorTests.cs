using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Connections;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Tests for <see cref="ConnectionPartEditor"/>: it shows any provider type through its entry, its fields and its permission
/// text, and owns the list of repositories a GitHub App can reach.
/// </summary>
public sealed class ConnectionPartEditorTests : BunitContext
{
    private static readonly ConnectionProviderType GitHub = ConnectionProviderTypes.Find(ProviderTypes.GitHub)!;

    private ConnectionDraft _draft = ConnectionDraft.New(GitHub, ProviderKind.Repository);

    /// <summary>The editor with a parent that keeps the draft, as the forms do.</summary>
    private IRenderedComponent<ConnectionPartEditor> Show(
        ProviderKind kind = ProviderKind.Repository, Action<ComponentParameterCollectionBuilder<ConnectionPartEditor>>? more = null)
    {
        IRenderedComponent<ConnectionPartEditor>? cut = null;
        cut = Render<ConnectionPartEditor>(p =>
        {
            p.Add(e => e.Draft, _draft).Add(e => e.Kind, kind).Add(e => e.DraftChanged, (ConnectionDraft d) =>
            {
                _draft = d;
                cut!.Render(q => q.Add(e => e.Draft, d));
            });
            more?.Invoke(p);
        });
        return cut;
    }

    private static AngleSharp.Dom.IElement Field(IRenderedComponent<ConnectionPartEditor> cut, string label) =>
        cut.FindAll(".form-group").Single(g => g.QuerySelector("label")!.TextContent.Trim() == label).QuerySelector("input, select")!;

    private static string[] Labels(IRenderedComponent<ConnectionPartEditor> cut) =>
        cut.FindAll(".form-group > label").Select(l => l.TextContent.Trim()).ToArray();

    /// <summary>What <see cref="CodingAgent.Pipeline.Services.ConnectionDraftRules"/> refuses when it is empty.</summary>
    [Theory]
    [InlineData(ProviderTypes.GitHub, "Client ID", "Installation ID", "Private Key (.pem file)", "Owner", "Repository")]
    [InlineData(ProviderTypes.GitLab, "Access Token", "Project ID")]
    public void RequiredFields_AreMarked(string type, params string[] required)
    {
        _draft = ConnectionDraft.New(ConnectionProviderTypes.Find(type)!, ProviderKind.Repository);

        Show(ProviderKind.Repository).FindAll("label .required").Select(m => m.TextContent.Trim()).Should().Equal(required);
    }

    [Fact]
    public void ANewDraft_HasThePublicServer_AndForARepositoryTheBaseBranch()
    {
        ConnectionDraft.New(GitHub, ProviderKind.Repository).Settings.Should().Equal(
            new Dictionary<string, string> { [ProviderSettingKeys.ApiUrl] = "https://api.github.com", [ProviderSettingKeys.BaseBranch] = "main" });
        ConnectionDraft.New(ConnectionProviderTypes.Find(ProviderTypes.GitLab)!, ProviderKind.Issue).Settings.Should().Equal(
            new Dictionary<string, string> { [ProviderSettingKeys.ApiUrl] = "https://gitlab.com" });
    }

    [Fact]
    public void AStoredConnection_KeepsOnlyTheSettingsOfItsType()
    {
        var stored = new ProviderConfig
        {
            Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitLab, DisplayName = "x",
            Settings = new() { [ProviderSettingKeys.AccessToken] = "****", [ProviderSettingKeys.ProjectId] = "4", ["old"] = "value" }
        };

        ConnectionDraft.Of(stored).Settings.Should().Equal(
            new Dictionary<string, string> { [ProviderSettingKeys.AccessToken] = "****", [ProviderSettingKeys.ProjectId] = "4" });
    }

    [Theory]
    [InlineData(ProviderKind.Repository, true)]
    [InlineData(ProviderKind.Issue, false)]
    [InlineData(ProviderKind.Pipeline, false)]
    public void OnlyARepository_HasABaseBranch(ProviderKind kind, bool shown) => Labels(Show(kind)).Contains("Base Branch").Should().Be(shown);

    [Theory]
    [InlineData(ProviderTypes.GitHub)]
    [InlineData(ProviderTypes.GitLab)]
    public void EveryLabel_BelongsToItsField(string type)
    {
        _draft = ConnectionDraft.New(ConnectionProviderTypes.Find(type)!, ProviderKind.Repository);

        var groups = Show().FindAll(".form-group");

        groups.Select(g => g.QuerySelector("label")!.GetAttribute("for")).Should().OnlyHaveUniqueItems()
            .And.Equal(groups.Select(g => g.QuerySelector("input, select")!.Id)).And.NotContainNulls();
    }

    [Fact]
    public void WhatIsTyped_ChangesOnlyThatSetting()
    {
        var cut = Show();

        Field(cut, "Client ID").Input("Iv1.shop");
        Field(cut, "Owner").Input("acme");
        Field(cut, "Base Branch").Input("develop");

        _draft.Settings.Should().Equal(new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://api.github.com", [ProviderSettingKeys.BaseBranch] = "develop",
            [ProviderSettingKeys.ClientId] = "Iv1.shop", [ProviderSettingKeys.Owner] = "acme"
        });
    }

    [Fact]
    public void AnotherProvider_StartsEmpty_WithItsOwnFields()
    {
        var cut = Show();
        Field(cut, "Client ID").Input("Iv1.shop");

        cut.Find("[data-testid=connection-provider]").Change(ProviderTypes.GitLab);

        _draft.ProviderType.Should().Be(ProviderTypes.GitLab);
        _draft.Settings.Should().NotContainKey(ProviderSettingKeys.ClientId);
        Labels(cut).Should().Equal("Provider", "API URL", "Access Token", "Project ID", "Base Branch");
    }

    // ── Repositories of a GitHub App ────────────────────────────────────

    [Fact]
    public async Task FetchedRepositories_CanBePicked()
    {
        ProviderConfig? asked = null;
        var cut = Show(more: p => p.Add(e => e.FetchRepositories, (ProviderConfig c) =>
        {
            asked = c;
            return Task.FromResult<IReadOnlyList<UiRepository>>([new("acme/web", "acme", "web"), new("acme/api", "acme", "api")]);
        }));
        Field(cut, "Client ID").Input("Iv1.shop");

        await cut.Find(".btn-edit").ClickAsync(new());
        Field(cut, "Repository").Change("acme/api");

        asked!.Settings[ProviderSettingKeys.ClientId].Should().Be("Iv1.shop");
        (_draft.Value(ProviderSettingKeys.Owner), _draft.Value(ProviderSettingKeys.Repo)).Should().Be(("acme", "api"));
        cut.Find(".settings-status").TextContent.Should().Be("Credentials valid: 2 repositories found.");
    }

    [Fact]
    public async Task AFailedFetch_SaysWhy()
    {
        var cut = Show(more: p => p.Add(e => e.FetchRepositories, (ProviderConfig _) => throw new InvalidOperationException("Enter the credentials again.")));

        await cut.Find(".btn-edit").ClickAsync(new());

        cut.Find(".settings-status.status-error").TextContent.Should().Be("Enter the credentials again.");
        cut.Find(".btn-edit").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task AFetchThatEndsAfterTheProviderChanged_IsForgotten()
    {
        var answer = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        var cut = Show(more: p => p.Add(e => e.FetchRepositories, (ProviderConfig _) => answer.Task));
        var fetch = cut.Find(".btn-edit").ClickAsync(new());
        cut.Find(".btn-edit").TextContent.Trim().Should().Be("Loading...");

        cut.Find("[data-testid=connection-provider]").Change(ProviderTypes.GitLab);
        cut.Find("[data-testid=connection-provider]").Change(ProviderTypes.GitHub);
        answer.SetResult([new("acme/web", "acme", "web")]);
        await fetch;

        cut.FindAll(".settings-status").Should().BeEmpty();
        Labels(cut).Should().Contain("Owner", "the list belonged to the credentials entered before");
    }

    [Fact]
    public async Task OtherCredentials_ForgetTheList()
    {
        var cut = Show(more: p => p.Add(e => e.FetchRepositories, (ProviderConfig _) => Task.FromResult<IReadOnlyList<UiRepository>>([new("acme/web", "acme", "web")])));
        await cut.Find(".btn-edit").ClickAsync(new());
        Labels(cut).Should().NotContain("Owner");
        Field(cut, "Base Branch").Input("develop");
        Labels(cut).Should().NotContain("Owner");

        Field(cut, "Installation ID").Input("99");

        Labels(cut).Should().Contain("Owner");
    }

    // ── Hints ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("GitHub", ProviderKind.Repository, RepositoryRole.Work, "The app needs: Contents and Pull requests (read and write), Actions (read).")]
    [InlineData("GitHub", ProviderKind.Repository, RepositoryRole.Brain, "The app needs: Contents and Pull requests (read and write), Actions (read).")]
    [InlineData("GitHub", ProviderKind.Issue, RepositoryRole.Work, "The app needs: Issues (read and write).")]
    [InlineData("GitHub", ProviderKind.Pipeline, RepositoryRole.Work, "The app needs: Actions (read).")]
    [InlineData("GitLab", ProviderKind.Repository, RepositoryRole.Work, "The token needs the scope api and at least the role Developer.")]
    [InlineData("GitLab", ProviderKind.Repository, RepositoryRole.Brain, "The token needs the scope api and a role that may push to the base branch, by default Maintainer.")]
    [InlineData("GitLab", ProviderKind.Issue, RepositoryRole.Work, "The token needs the scope api and at least the role Developer.")]
    [InlineData("GitLab", ProviderKind.Pipeline, RepositoryRole.Work, "The token needs the scope read_api and at least the role Reporter.")]
    public void ThePermissions_AreThoseOfTheKind(string type, ProviderKind kind, RepositoryRole role, string expected)
    {
        _draft = ConnectionDraft.New(ConnectionProviderTypes.Find(type)!, kind);

        Show(kind, p => p.Add(e => e.Role, role)).Find("[data-testid=connection-permissions]").TextContent.Should().Be(expected);
    }

    [Fact]
    public void ACopiedKey_NeedsThePermissionsOfItsCopiesToo()
    {
        Show(more: p => p.Add(e => e.AlsoServes, [ProviderKind.Issue, ProviderKind.Pipeline])).Find("[data-testid=connection-permissions]").TextContent
            .Should().Be("The app needs: Contents, Pull requests and Issues (read and write), Actions (read).");
        ConnectionPermissions.Text(ProviderTypes.GitLab, [new(ProviderKind.Repository), new(ProviderKind.Issue)])
            .Should().Be("The token needs the scope api and at least the role Developer.");
    }

    [Fact]
    public void TheAllowedServers_AreShownToWhomTheyLimit()
    {
        Show().FindAll("[data-testid=allowed-servers]").Should().BeEmpty();
        Show(more: p => p.Add(e => e.AllowedServers, ["https://api.github.com", "https://git.example.com"])).Find("[data-testid=allowed-servers]").TextContent
            .Should().Be("Allowed servers: https://api.github.com, https://git.example.com");
    }

    // ── A provider type that does not exist yet ─────────────────────────

    private sealed class CloudFields : ConnectionFieldsBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "input");
            builder.AddAttribute(1, "class", "cloud-region");
            builder.AddAttribute(2, "value", Value("region"));
            builder.AddAttribute(3, "oninput", EventCallback.Factory.Create<ChangeEventArgs>(this, e => SetAsync("region", e.Value)));
            builder.CloseElement();
        }
    }

    [Fact]
    public void ANewProviderType_NeedsNoChangeOfTheEditor()
    {
        var cloud = new ConnectionProviderType("Cloud", "Cloud CI", [ProviderKind.Pipeline], ["region"], ["region"]);
        IRenderedComponent<ConnectionPartEditor> ShowBoth(ProviderKind kind) => Show(kind, p => p
            .Add(e => e.Types, [.. ConnectionProviderTypes.All, cloud])
            .Add(e => e.Fields, new Dictionary<string, RenderFragment<ConnectionFieldsContext>>(ConnectionFieldComponents.All) { ["Cloud"] = ConnectionFieldComponents.Show<CloudFields>() }));

        ShowBoth(ProviderKind.Issue).FindAll("[data-testid=connection-provider] option").Select(o => o.TextContent)
            .Should().Equal(["GitHub", "GitLab"], "it supports no trackers");
        var cut = ShowBoth(ProviderKind.Pipeline);
        cut.Find("[data-testid=connection-provider]").Change("Cloud");
        cut.Find(".cloud-region").Input("europe");

        (_draft.ProviderType, _draft.Value("region")).Should().Be(("Cloud", "europe"));
        cut.FindAll("[data-testid=connection-permissions]").Should().BeEmpty();
    }
}
