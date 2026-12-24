using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="McpServerForms"/>: the mapping between an MCP server and its form.
/// </summary>
public class McpServerFormsTests
{
    [Fact]
    public void RoundTrip_StdioServer_IsLossless()
    {
        var server = new McpServerConfig
        {
            Name = "remote",
            Command = "npx",
            Args = ["-y", "mcp-remote", "--header", "Authorization: Bearer x"],
            Env = new Dictionary<string, string> { ["TOKEN"] = "****" },
            AutoApprove = ["search"],
            Disabled = true,
        };

        var result = McpServerForms.ToConfig(McpServerForms.ToForm(server), server);

        result.Should().BeEquivalentTo(server, o => o.WithStrictOrdering());
    }

    [Fact]
    public void RoundTrip_SseServer_KeepsUrlAndHeaders()
    {
        var server = new McpServerConfig
        {
            Name = "events",
            Type = "sse",
            Url = "https://mcp.example.test/sse",
            Headers = new Dictionary<string, string> { ["Authorization"] = "****" },
        };

        var result = McpServerForms.ToConfig(McpServerForms.ToForm(server), server);

        result.Should().BeEquivalentTo(server, o => o.WithStrictOrdering());
    }

    [Fact]
    public void RoundTrip_ArgumentWithALineBreakOrEmpty_IsKeptWhenTheTextWasNotEdited()
    {
        var server = new McpServerConfig { Name = "script", Command = "sh", Args = ["-c", "line 1\nline 2", ""] };

        var result = McpServerForms.ToConfig(McpServerForms.ToForm(server), server);

        result.Should().BeEquivalentTo(server, o => o.WithStrictOrdering());
    }

    [Fact]
    public void ToConfig_SplitsArgumentsAtLineBreaksOnly()
    {
        var form = new McpServerFormModel
        {
            Name = "remote",
            Command = "npx",
            Args = "-y\r\nmcp-remote\n\n--header\nAuthorization: Bearer x\n",
        };

        var result = McpServerForms.ToConfig(form, original: null);

        result.Args.Should().Equal("-y", "mcp-remote", "--header", "Authorization: Bearer x");
    }

    [Fact]
    public void ToConfig_SwitchedFromHttpToStdio_DropsUrlAndHeaders()
    {
        var server = new McpServerConfig
        {
            Name = "remote",
            Type = "http",
            Url = "https://mcp.example.test/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = "****" },
        };
        var form = McpServerForms.ToForm(server);
        form.Type = "stdio";
        form.Command = "uvx";
        // The arguments of an existing server are edited, so the stored ones must not come back.
        form.Args = "some-mcp@1\n--flag";

        var result = McpServerForms.ToConfig(form, server);

        result.Url.Should().BeNull();
        result.Headers.Should().BeEmpty();
        result.Command.Should().Be("uvx");
        result.Args.Should().Equal("some-mcp@1", "--flag");
    }

    [Theory]
    [InlineData("a", "stdio", "uvx", "", true)]
    [InlineData("a", "stdio", "", "https://x.test", false)]
    [InlineData("a", "http", "", "https://x.test", true)]
    [InlineData("a", "sse", "", "https://x.test", true)]
    [InlineData("a", "sse", "uvx", "", false)]
    [InlineData("", "stdio", "uvx", "", false)]
    public void IsComplete_NeedsANameAndAUrlOrACommand(string name, string type, string command, string url, bool expected)
    {
        var form = new McpServerFormModel { Name = name, Type = type, Command = command, Url = url };

        McpServerForms.IsComplete(form).Should().Be(expected);
    }

    [Fact]
    public void ToForm_NullEnvAndHeaders_GivesEmptyText()
    {
        var server = new McpServerConfig { Name = "legacy", Command = "uvx" } with { Env = null!, Headers = null! };

        var form = McpServerForms.ToForm(server);

        form.EnvVars.Should().BeEmpty();
        form.Headers.Should().BeEmpty();
        McpServerForms.ToForm(new McpServerConfig { Name = "events", Type = "SSE" }).Type.Should().Be("sse");
    }
}
