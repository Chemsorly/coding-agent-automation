using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Every section of Settings → Connections groups its connections by who can use them.</summary>
public sealed class ProviderSectionOwnedTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";

    private static ProviderConfig Connection(string name, ProviderKind kind, string? owner = null) =>
        new() { Id = name, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = name, OwnerProjectId = owner };

    private void GroupsByOwner<TSection>(ProviderKind kind) where TSection : ProviderSectionBase
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        IRenderedComponent<TSection> Show(params ProviderConfig[] all) => Render<TSection>(p => p.Add(s => s.Providers, [.. all])
            .Add(s => s.ProviderClient, Mock.Of<IUiProviderClient>()).Add(s => s.Projects, [new PipelineProject { Id = Shop, Name = "Web shop" }]));
        static string[] Names(IRenderedComponent<TSection> cut) => cut.FindAll(".provider-card strong").Select(s => s.TextContent).ToArray();

        var cut = Show(Connection("shared", kind), Connection("shop", kind, Shop));
        cut.FindAll("[data-testid=connection-group] h3").Select(h => h.FirstChild!.TextContent.Trim()).Should().Equal("Global", "Web shop");
        Names(cut).Should().Equal("shared", "shop");
    }

    [Fact] public void IssueTrackers() => GroupsByOwner<IssueProviderSection>(ProviderKind.Issue);
    [Fact] public void Repositories() => GroupsByOwner<RepoProviderSection>(ProviderKind.Repository);
    [Fact] public void Ci() => GroupsByOwner<PipelineProviderSection>(ProviderKind.Pipeline);
}
