using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Settings → Connections lists the global connections; those of a project are managed on its page and shown here on request.</summary>
public sealed class ProviderSectionOwnedTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";

    private static ProviderConfig Connection(string name, ProviderKind kind, string? owner = null) =>
        new() { Id = name, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = name, OwnerProjectId = owner };

    private void ShowsTheProjectsOnRequest<TSection>(ProviderKind kind) where TSection : ProviderSectionBase
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        IRenderedComponent<TSection> Show(params ProviderConfig[] all) => Render<TSection>(p => p.Add(s => s.Providers, [.. all])
            .Add(s => s.ProviderClient, Mock.Of<IUiProviderClient>()).Add(s => s.Projects, [new PipelineProject { Id = Shop, Name = "Web shop" }]));
        static string[] Names(IRenderedComponent<TSection> cut) => cut.FindAll(".provider-card strong").Select(s => s.TextContent).ToArray();

        var cut = Show(Connection("shared", kind), Connection("shop", kind, Shop));
        Names(cut).Should().Equal("shared");
        cut.Find(".connections-switch").TextContent.Trim().Should().Be("Also show connections of projects (1)");
        cut.Find("[data-testid=show-project-connections]").Change(true);
        Names(cut).Should().Equal("shared", "shop");

        Show(Connection("shared", kind)).FindAll(".connections-switch").Should().BeEmpty("no project owns one");
    }

    [Fact] public void IssueTrackers() => ShowsTheProjectsOnRequest<IssueProviderSection>(ProviderKind.Issue);
    [Fact] public void Repositories() => ShowsTheProjectsOnRequest<RepoProviderSection>(ProviderKind.Repository);
    [Fact] public void Ci() => ShowsTheProjectsOnRequest<PipelineProviderSection>(ProviderKind.Pipeline);
}
