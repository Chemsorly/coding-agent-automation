using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for McpServerEditor, the server table and form of the agent profile and the project page. The tests of
/// both pages cover what the pages do with it, including Remove while a form is open.
/// </summary>
public class McpServerEditorTests : BunitContext
{
    private const string NameInput = "input[placeholder='e.g. context7']";
    private const string CommandInput = "input[placeholder='e.g. uvx']";
    private const string UrlInput = "input[placeholder='e.g. https://mcp.context7.com/mcp']";

    private static readonly McpServerConfig CommandServer = new()
    {
        Name = "local",
        Command = "uvx",
        Args = ["server@latest", "--flag"],
        Env = new Dictionary<string, string> { ["LOG"] = "debug" },
    };

    private static readonly McpServerConfig UrlServer = new()
    {
        Name = "remote",
        Type = "http",
        Url = "https://mcp.example.test/mcp",
        Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer x" },
        Disabled = true,
    };

    private readonly List<McpServerConfig> _servers = [];
    private readonly McpServerEditorState _state = new();

    private IRenderedComponent<McpServerEditor> RenderEditor(bool canEdit = true) =>
        Render<McpServerEditor>(p => p
            .Add(e => e.Servers, _servers)
            .Add(e => e.State, _state)
            .Add(e => e.CanEdit, canEdit));

    private static string? Value(IRenderedComponent<McpServerEditor> cut, string selector) => cut.Find(selector).GetAttribute("value");

    private static void SaveServer(IRenderedComponent<McpServerEditor> cut) =>
        cut.FindAll("button").Single(b => b.TextContent == "Save Server").Click();

    [Fact]
    public void Table_ShowsEachServer()
    {
        _servers.AddRange([CommandServer, UrlServer]);

        var cut = RenderEditor();

        cut.FindAll("tbody tr").SelectMany(r => r.Children.Take(3)).Select(c => c.TextContent).Should().Equal(
            "local", "stdio", "uvx server@latest --flag",
            "remote", "http", "https://mcp.example.test/mcp");
        cut.FindAll("tbody .status-icon").Select(i => i.GetAttribute("aria-label")).Should().Equal("Enabled", "Disabled");
    }

    [Fact]
    public void WithoutCanEdit_ShowsOnlyTheTable_EvenWithAnOpenForm()
    {
        _servers.Add(CommandServer);
        _state.IsOpen = true;

        var cut = RenderEditor(canEdit: false);

        cut.FindAll("th").Select(h => h.TextContent).Should().Equal("Name", "Type", "Command / URL", "Enabled");
        cut.FindAll("tbody td").Should().HaveCount(4);
        cut.FindAll("button, input, select, textarea").Should().BeEmpty();
    }

    [Fact]
    public void Edit_ShowsEveryValueOfACommandServer()
    {
        _servers.Add(CommandServer);
        var cut = RenderEditor();

        cut.Find(".btn-edit").Click();

        cut.Find("h4").TextContent.Should().Be("Edit MCP Server");
        Value(cut, NameInput).Should().Be("local");
        Value(cut, "select").Should().Be("stdio");
        Value(cut, CommandInput).Should().Be("uvx");
        Value(cut, "[data-testid='mcp-args']").Should().Be("server@latest\n--flag");
        Value(cut, "[data-testid='mcp-env']").Should().Be("LOG=debug");
        cut.Find("input[type='checkbox']").HasAttribute("checked").Should().BeTrue();
    }

    [Fact]
    public void Edit_ShowsEveryValueOfAUrlServer()
    {
        _servers.Add(UrlServer);
        var cut = RenderEditor();

        cut.Find(".btn-edit").Click();

        Value(cut, NameInput).Should().Be("remote");
        Value(cut, "select").Should().Be("http");
        Value(cut, UrlInput).Should().Be("https://mcp.example.test/mcp");
        Value(cut, "textarea").Should().Be("Authorization=Bearer x");
        cut.Find("input[type='checkbox']").HasAttribute("checked").Should().BeFalse();
    }

    [Fact]
    public void SaveServer_StoresWhatWasTypedForACommandServer()
    {
        var cut = RenderEditor();
        cut.Find(".btn-add").Click();
        cut.Find("h4").TextContent.Should().Be("Add MCP Server");

        cut.Find(NameInput).Change("local");
        cut.Find(CommandInput).Change("uvx");
        cut.Find("[data-testid='mcp-args']").Input("server@latest\n--flag");
        cut.Find("[data-testid='mcp-env']").Input("LOG=debug");
        cut.Find("input[type='checkbox']").Change(false);
        SaveServer(cut);

        _servers.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(CommandServer with { Disabled = true }, o => o.WithStrictOrdering());
        cut.FindAll("tbody tr").Should().ContainSingle();
        cut.FindAll(".btn-add").Should().ContainSingle("the form is closed");
    }

    [Fact]
    public void SaveServer_StoresWhatWasTypedForAUrlServer()
    {
        var cut = RenderEditor();
        cut.Find(".btn-add").Click();

        cut.Find(NameInput).Change("remote");
        cut.Find("select").Change("http");
        cut.Find(UrlInput).Change("https://mcp.example.test/mcp");
        cut.Find("textarea").Input("Authorization=Bearer x");
        cut.Find("input[type='checkbox']").Change(false);
        SaveServer(cut);

        _servers.Should().ContainSingle().Which.Should().BeEquivalentTo(UrlServer, o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData("", "uvx")]
    [InlineData("local", "")]
    public void SaveServer_WithoutANameOrACommand_KeepsTheFormOpen(string name, string command)
    {
        var cut = RenderEditor();
        cut.Find(".btn-add").Click();
        cut.Find(NameInput).Change(name);
        cut.Find(CommandInput).Change(command);

        SaveServer(cut);

        _servers.Should().BeEmpty();
        cut.Find("h4").TextContent.Should().Be("Add MCP Server");
    }

    [Fact]
    public void Cancel_ClosesTheFormAndLeavesTheServer()
    {
        _servers.Add(CommandServer);
        var cut = RenderEditor();
        cut.Find(".btn-edit").Click();
        cut.Find(NameInput).Change("changed");

        cut.Find(".btn-cancel").Click();

        _servers.Should().ContainSingle().Which.Should().BeSameAs(CommandServer);
        cut.FindAll("h4").Should().BeEmpty();
        cut.FindAll(".btn-add").Should().ContainSingle();
    }

    [Fact]
    public void Add_AfterACancelledEdit_AppendsANewServer()
    {
        _servers.Add(CommandServer);
        var cut = RenderEditor();
        cut.Find(".btn-edit").Click();
        cut.Find(".btn-cancel").Click();

        cut.Find(".btn-add").Click();
        Value(cut, NameInput).Should().BeEmpty();
        cut.Find(NameInput).Change("second");
        cut.Find(CommandInput).Change("npx");
        SaveServer(cut);

        _servers.Select(s => (s.Name, s.Command)).Should().Equal(("local", "uvx"), ("second", "npx"));
    }
}
