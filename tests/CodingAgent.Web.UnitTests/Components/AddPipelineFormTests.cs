using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Connections;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Tests for <see cref="AddPipelineForm"/> (spec 062 4): its defaults, its choices per part, and where a refusal shows.</summary>
public sealed class AddPipelineFormTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private UiAddRepositoryRequest? _sent;

    private static ProviderConfig Connection(
        string id, ProviderKind kind, bool isProjects = true, string type = ProviderTypes.GitHub, RepositoryRole role = RepositoryRole.Work, string repo = "stored") => new()
    {
        Id = id, Kind = kind, ProviderType = type, DisplayName = $"Name of {id}", RepositoryRole = role, OwnerProjectId = isProjects ? Shop : null,
        Settings = type == ProviderTypes.GitLab
            ? new() { [ProviderSettingKeys.ApiUrl] = "https://gitlab.com", [ProviderSettingKeys.ProjectId] = "3907" }
            : new() { [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = repo }
    };

    private static UiProjectConnections PageWith(params ProviderConfig[] owned) => new(
        owned.Select(c => new UiProjectConnection(c, [])).ToList(), [new UiConnectionName("g1", "Global brain 1")], null,
        ["https://api.github.com", "https://gitlab.com"], ["dotnet", "node"], 0)
    {
        QualityGates = [new(".NET gate", ["dotnet"]), new("Node gate", ["node", "npm"])],
        Reviewers = [new("Default Reviewers", []), new(".NET Reviewers", ["DotNet"])],
    };

    private IRenderedComponent<AddPipelineForm> Show(
        UiProjectConnections? page = null, IReadOnlyList<ProviderConfig>? global = null, bool projectsInUse = true, string projectId = Shop, Exception? refusal = null) =>
        Render<AddPipelineForm>(p => p.Add(f => f.ProjectId, projectId).Add(f => f.ProjectName, "Web shop").Add(f => f.Page, page ?? PageWith())
            .Add(f => f.GlobalConnections, global).Add(f => f.ProjectsInUse, projectsInUse)
            .Add(f => f.Add, r =>
            {
                _sent = r;
                return refusal is null ? Task.CompletedTask : Task.FromException(refusal);
            }));

    private static AngleSharp.Dom.IElement Part(IRenderedComponent<AddPipelineForm> cut, string part) => cut.Find($"[data-testid=part-{part}]");

    private static AngleSharp.Dom.IElement Field(IRenderedComponent<AddPipelineForm> cut, string part, string label) =>
        Part(cut, part).QuerySelectorAll(".form-group").First(g => g.QuerySelector("label")!.TextContent.Trim() == label).QuerySelector("input, select")!;

    private static void EnterGitHub(IRenderedComponent<AddPipelineForm> cut, string part = "repository", string repo = "storefront")
    {
        Field(cut, part, "Client ID").Input("Iv1.shop");
        Field(cut, part, "Installation ID").Input("42");
        Field(cut, part, "Owner").Input("acme");
        Field(cut, part, "Repository").Input(repo);
        cut.FindComponents<ConnectionPartEditor>().Single(e => Part(cut, part).InnerHtml.Contains(e.Find("select").Id!))
            .FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(InputFileContent.CreateFromText("key", "app.pem"));
    }

    private static void Choose(IRenderedComponent<AddPipelineForm> cut, string group, RepositoryPartMode mode) =>
        cut.Find($"[data-testid={group}-{mode}]").Change(true);

    private static void Save(IRenderedComponent<AddPipelineForm> cut) => cut.Find("[data-testid=add-pipeline-save]").Click();

    // ── Defaults ────────────────────────────────────────────────────────

    [Fact]
    public void OnlyTheRepository_HasToBeEntered()
    {
        var cut = Show();
        EnterGitHub(cut);
        Save(cut);

        _sent.Should().NotBeNull(cut.Markup);
        _sent!.Name.Should().Be("storefront", "the name follows the repository");
        _sent.Repository.Draft!.Settings.Should().Contain(new KeyValuePair<string, string>[]
        {
            new(ProviderSettingKeys.Owner, "acme"), new(ProviderSettingKeys.Repo, "storefront"), new(ProviderSettingKeys.BaseBranch, "main"),
            new(ProviderSettingKeys.PrivateKeyBase64, "a2V5"),
        });
        _sent.IssueTracker.Should().Be(new UiConnectionPart(null, true, null));
        _sent.Ci.Should().Be(new UiConnectionPart(null, true, null));
        (_sent.CreateLabels, _sent.ManagedByProject, _sent.BrainId, _sent.BrainReadOnly).Should().Be((true, false, null, false));
        (_sent.ImplementationEnabled, _sent.ReviewEnabled, _sent.DecompositionEnabled, _sent.TriageEnabled, _sent.HousekeepingEnabled)
            .Should().Be((true, true, false, false, false));
        _sent.StackLabels.Should().BeEmpty();
    }

    [Fact]
    public void TheDisplayName_IsMarkedAsRequired_AndCannotBeEmptied()
    {
        var cut = Show();
        EnterGitHub(cut);
        cut.Find("label[for=repository-name] .required").TextContent.Should().Be("Display name");
        cut.Markup.Should().Contain("Fields marked with * are required.");

        cut.Find("[data-testid=repository-name]").Input(" ");
        Save(cut);

        _sent.Should().BeNull();
        cut.Find("[data-testid=add-pipeline-error]").TextContent.Should().Be("Display Name is required.");
    }

    [Fact]
    public void ATypedName_StaysWhenTheRepositoryChanges()
    {
        var cut = Show();
        Field(cut, "repository", "Repository").Input("storefront");
        cut.Find("[data-testid=repository-name]").GetAttribute("value").Should().Be("storefront");

        cut.Find("[data-testid=repository-name]").Input("Shop");
        Field(cut, "repository", "Repository").Input("other");

        cut.Find("[data-testid=repository-name]").GetAttribute("value").Should().Be("Shop");
    }

    // ── The parts ───────────────────────────────────────────────────────

    [Fact]
    public void EachPart_CanBeAnotherProvider_AnExistingConnection_OrForCiNone()
    {
        var cut = Show(PageWith(Connection("t1", ProviderKind.Issue, type: ProviderTypes.GitLab), Connection("c1", ProviderKind.Pipeline)));
        EnterGitHub(cut);
        cut.FindAll("[data-testid=mixed-providers]").Should().BeEmpty();

        Choose(cut, "tracker", RepositoryPartMode.Another);
        cut.FindAll("[data-testid=mixed-providers]").Should().BeEmpty("a new tracker starts on the same provider");
        Part(cut, "tracker").QuerySelector("[data-testid=connection-existing]")!.Change("t1");
        cut.Find("[data-testid=mixed-providers]").TextContent.Should().Be(
            "Tracker and repository are on different providers: issues are not closed automatically when the change is merged.");
        cut.Find("[data-testid=connection-existing-place]").TextContent.Should().Be("GitLab · gitlab.com · project 3907");
        Choose(cut, "ci", RepositoryPartMode.None);
        Save(cut);

        _sent!.IssueTracker.Should().Be(new UiConnectionPart("t1", false, null));
        _sent.Ci.Should().BeNull();
    }

    [Fact]
    public void ANewTrackerOnGitLab_IsSentWithItsOwnFields()
    {
        var cut = Show();
        EnterGitHub(cut);
        Choose(cut, "tracker", RepositoryPartMode.Another);
        Part(cut, "tracker").QuerySelector("[data-testid=connection-provider]")!.Change(ProviderTypes.GitLab);
        Field(cut, "tracker", "Access Token").Input("glpat");
        Field(cut, "tracker", "Project ID").Input("4821");
        Save(cut);

        var draft = _sent!.IssueTracker.Draft!;
        (draft.Kind, draft.ProviderType, draft.Settings[ProviderSettingKeys.ProjectId]).Should().Be((ProviderKind.Issue, ProviderTypes.GitLab, "4821"));
        cut.FindAll("[data-testid=mixed-providers]").Should().ContainSingle();
    }

    [Fact]
    public void AnExistingRepositoryConnection_NamesTheRepository_AndItsCopies()
    {
        var cut = Show(PageWith(Connection("r1", ProviderKind.Repository, repo: "checkout-api")));
        Part(cut, "tracker").TextContent.Should().Contain("Issues of the same repository, copies the credentials");

        Part(cut, "repository").QuerySelector("[data-testid=connection-existing]")!.Change("r1");

        Part(cut, "tracker").TextContent.Should().Contain("Issues of acme/checkout-api, copies the credentials");
        Part(cut, "ci").TextContent.Should().Contain("CI of acme/checkout-api, copies the credentials");
        cut.Find("[data-testid=repository-name]").GetAttribute("value").Should().Be("Name of r1");
        Save(cut);
        _sent!.Repository.Should().Be(new UiConnectionPart("r1", false, null));
    }

    [Fact]
    public void SameAsRepository_NeedsAProviderThatHasThatKind()
    {
        var cut = Show(PageWith(Connection("r1", ProviderKind.Repository, type: "CodeHost")));
        cut.FindAll("[data-testid$=SameAsRepository]").Should().HaveCount(2);

        Part(cut, "repository").QuerySelector("[data-testid=connection-existing]")!.Change("r1");

        cut.FindAll("[data-testid$=SameAsRepository]").Should().BeEmpty("the provider has only repositories");
        cut.Find("[data-testid=tracker-Another]").HasAttribute("checked").Should().BeTrue();
        cut.Find("[data-testid=ci-None]").HasAttribute("checked").Should().BeTrue();
    }

    [Fact]
    public void ThePermissions_FollowWhatCopiesTheKey()
    {
        var cut = Show();
        string Permissions() => Part(cut, "repository").QuerySelector("[data-testid=connection-permissions]")!.TextContent;

        Permissions().Should().Be("The app needs: Contents, Pull requests and Issues (read and write), Actions (read).");
        Choose(cut, "tracker", RepositoryPartMode.Another);
        Permissions().Should().Be("The app needs: Contents and Pull requests (read and write), Actions (read).");
    }

    // ── Who sees what ───────────────────────────────────────────────────

    [Fact]
    public void AProjectAdmin_SeesTheAllowedServers_AndNoGlobalConnections_AndIsNotAskedWhoManages()
    {
        var cut = Show(PageWith(Connection("r1", ProviderKind.Repository), Connection("b1", ProviderKind.Repository, role: RepositoryRole.Brain)));

        cut.Find("[data-testid=allowed-servers]").TextContent.Should().Be("Allowed servers: https://api.github.com, https://gitlab.com");
        cut.FindAll("[data-testid=managed-by]").Should().BeEmpty();
        Part(cut, "repository").QuerySelectorAll("[data-testid=connection-existing] option").Select(o => o.TextContent)
            .Should().Equal(["New connection", "Name of r1"], "a brain is no repository to work on");
    }

    [Fact]
    public void TheGlobalAdmin_ChoosesFromBothGroups_AndSaysWhoManagesNewConnections()
    {
        var cut = Show(PageWith(Connection("r1", ProviderKind.Repository)), [Connection("r2", ProviderKind.Repository, isProjects: false)]);
        Part(cut, "repository").QuerySelectorAll("optgroup").Select(g => g.GetAttribute("label"))
            .Should().Equal("Global repository connections", "Project repository connections");
        cut.FindAll("[data-testid=allowed-servers]").Should().BeEmpty("the list does not limit them");
        cut.FindAll("[data-testid=managed-by] option").Select(o => o.TextContent).Should().Equal("Global admin", "Web shop");

        EnterGitHub(cut);
        cut.Find("[data-testid=managed-by]").Change("project");
        Save(cut);
        _sent!.ManagedByProject.Should().BeTrue();

        Part(cut, "repository").QuerySelector("[data-testid=connection-existing]")!.Change("r2");
        cut.FindAll("[data-testid=managed-by]").Should().BeEmpty("the owner of the repository connection decides");
        Save(cut);
        _sent!.ManagedByProject.Should().BeFalse();
    }

    [Fact]
    public void InTheDefaultProject_NobodyIsAsked_AndNoOwnBrainIsSuggested()
    {
        var cut = Show(global: [], projectId: WellKnownIds.DefaultProjectId);

        cut.FindAll("[data-testid=managed-by]").Should().BeEmpty();
        cut.FindAll("[data-testid=own-brain-hint]").Should().BeEmpty();
    }

    [Fact]
    public void WithoutProjects_NoWordIsSaidAboutThem()
    {
        var cut = Show(PageWith() with { GlobalBrains = [new UiConnectionName("g1", "Knowledge")] },
            [Connection("r2", ProviderKind.Repository, isProjects: false)], projectsInUse: false, projectId: WellKnownIds.DefaultProjectId);
        cut.Find("[data-testid=repository-brain]").Change("g1");

        cut.FindAll("optgroup").Should().BeEmpty();
        cut.Find("[data-testid=brain-sharing-hint]").GetAttribute("title").Should().Be(
            "Every repository that uses a brain can read its inbox files and skills. Repositories that must not share this must use separate brains.");
        cut.Markup.ToLowerInvariant().Should().NotContain("global").And.NotContain("project brain").And.NotContain("web shop");
        Part(cut, "tracker").TextContent.Should().Contain("Other provider, or one that already exists");
    }

    // ── Brain, labels, switches ─────────────────────────────────────────

    [Fact]
    public void ABrain_SaysWhoSharesIt_AndCanBeReadOnly()
    {
        var cut = Show(PageWith(Connection("b1", ProviderKind.Repository, role: RepositoryRole.Brain)));
        cut.FindAll("[data-testid=repository-brain] optgroup").Select(g => g.GetAttribute("label")).Should().Equal("Global brains", "Project brains");
        cut.FindAll("[data-testid=repository-brain-read-only]").Should().BeEmpty();

        cut.Find("[data-testid=repository-brain]").Change("g1");
        cut.Find("[data-testid=repository-brain]").Change("b1");
        cut.Find("[data-testid=brain-sharing-hint]").GetAttribute("title").Should().StartWith("Any project can use a global brain, only its own project a project brain. Every repository");
        cut.Find("[data-testid=repository-brain-read-only]").Change(true);
        EnterGitHub(cut);
        Save(cut);

        (_sent!.BrainId, _sent.BrainReadOnly).Should().Be(("b1", true));
        cut.FindAll("[data-testid=own-brain-hint]").Should().BeEmpty("the project has one");
    }

    [Fact]
    public void AProjectWithoutAnOwnBrain_IsToldWhereToAddOne()
    {
        var hint = Show().Find("[data-testid=own-brain-hint]");

        hint.TextContent.Should().Be("Your own brain: add it on the Pipelines tab of the project first.");
        hint.QuerySelector("a")!.GetAttribute("href").Should().Be($"projects/{Shop}?tab=pipelines");
    }

    [Fact]
    public void WhatTheStackLabelsPick_ShowsWhileTyping()
    {
        var cut = Show();
        string[] Picked(string kind) => cut.FindAll($"[data-testid=picked-{kind}] .label-preview-item").Select(e => e.TextContent.Trim()).ToArray();

        Picked("gates").Should().BeEmpty();
        cut.Find("[data-testid=picked-gates]").TextContent.Should().Contain("none");
        Picked("reviewers").Should().Equal(["Default Reviewers"], "it matches no label, so it always applies");

        cut.Find("[data-testid=repository-labels]").Input("DOTNET");
        Picked("gates").Should().Equal(".NET gate");
        Picked("reviewers").Should().Equal("Default Reviewers", ".NET Reviewers");

        cut.Find("[data-testid=repository-labels]").Input("npm, dotnet");
        Picked("gates").Should().Equal(".NET gate", "Node gate");
    }

    [Fact]
    public void LabelsAndSwitches_AreSent()
    {
        var cut = Show();
        cut.Find("[data-testid=stack-labels-hint]").TextContent.Should().Be("Labels pick the quality gates and reviewers. In use here: dotnet, node.");
        EnterGitHub(cut);
        cut.Find("[data-testid=repository-labels]").Input(" dotnet, node ,");
        // Each to the opposite of its default, so that one that is not sent shows.
        var switches = cut.FindAll(".choice-switches input").Select(e => e.HasAttribute("checked")).ToList();
        switches.Should().Equal(true, true, false, false, false);
        for (var i = 0; i < switches.Count; i++)
            cut.FindAll(".choice-switches input")[i].Change(!switches[i]);
        cut.Find("[data-testid=create-labels]").Change(false);
        Save(cut);

        _sent!.StackLabels.Should().Equal("dotnet", "node");
        (_sent.ImplementationEnabled, _sent.ReviewEnabled, _sent.DecompositionEnabled, _sent.TriageEnabled, _sent.HousekeepingEnabled, _sent.CreateLabels)
            .Should().Be((false, false, true, true, true, false));
    }

    // ── Refusals ────────────────────────────────────────────────────────

    [Fact]
    public void MissingFields_ShowAtTheirPart_AndNothingIsSent()
    {
        var cut = Show();
        Choose(cut, "ci", RepositoryPartMode.Another);

        Save(cut);

        _sent.Should().BeNull();
        Part(cut, "repository").QuerySelector("[data-testid=part-error]")!.TextContent.Should().Be("Client ID is required.");
        Part(cut, "ci").QuerySelector("[data-testid=part-error]")!.TextContent.Should().Be("Client ID is required.");
        Part(cut, "tracker").QuerySelector("[data-testid=part-error]").Should().BeNull();
        cut.Find("[data-testid=add-pipeline-error]").TextContent.Should().Be("Display Name is required.");
    }

    [Fact]
    public void ARefusedPart_IsNamedThere_AndTheInputStays()
    {
        var cut = Show(refusal: new RepositoryRefusedException(UiRepositoryPart.IssueTracker, "The GitHub App has no write access to issues."));
        EnterGitHub(cut);

        Save(cut);

        Part(cut, "tracker").QuerySelector("[data-testid=part-error]")!.TextContent.Should().Be("The GitHub App has no write access to issues.");
        Field(cut, "repository", "Repository").GetAttribute("value").Should().Be("storefront");
        cut.Find("[data-testid=add-pipeline-save]").HasAttribute("disabled").Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARefusalOfTheWhole_ShowsAboveTheButtons(bool isRefusal)
    {
        var cut = Show(refusal: isRefusal
            ? new RepositoryRefusedException(null, "This repository is already connected in another project. Ask a global admin.")
            : new InvalidOperationException("Another change is being saved. Try again."));
        EnterGitHub(cut);

        Save(cut);

        cut.Find("[data-testid=add-pipeline-error]").TextContent.Should().Be(isRefusal
            ? "This repository is already connected in another project. Ask a global admin." : "Another change is being saved. Try again.");
        cut.FindAll("[data-testid=part-error]").Should().BeEmpty();
    }

    [Fact]
    public async Task WhileItSaves_TheButtonSaysSo()
    {
        var answer = new TaskCompletionSource();
        var cut = Render<AddPipelineForm>(p => p.Add(f => f.ProjectId, Shop).Add(f => f.ProjectName, "Web shop").Add(f => f.Page, PageWith())
            .Add(f => f.Add, _ => answer.Task));
        EnterGitHub(cut);

        var save = cut.Find("[data-testid=add-pipeline-save]").ClickAsync(new());
        cut.Find("[data-testid=add-pipeline-save]").TextContent.Should().Be("Checking the connections...");
        cut.Find("[data-testid=add-pipeline-save]").HasAttribute("disabled").Should().BeTrue();
        answer.SetResult();
        await save;

        cut.Find("[data-testid=add-pipeline-save]").TextContent.Should().Be("Add pipeline");
    }
}
