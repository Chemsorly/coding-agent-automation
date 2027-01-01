using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Services;

/// <summary>The open form of one MCP server: every value as the text its input shows.</summary>
public sealed class McpServerFormModel
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "stdio";
    public string Command { get; set; } = "";

    /// <summary>One argument per line.</summary>
    public string Args { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>One KEY=VALUE per line.</summary>
    public string EnvVars { get; set; } = "";

    /// <summary>One KEY=VALUE per line.</summary>
    public string Headers { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// The server form of a McpServerEditor. The page holds it, so a half-typed server outlives the component, which the
/// project page disposes on a tab switch.
/// </summary>
public sealed class McpServerEditorState
{
    public bool IsOpen { get; set; }

    /// <summary>The position of the edited server, -1 for a new one.</summary>
    public int EditingIndex { get; set; } = -1;

    public McpServerFormModel Form { get; set; } = new();
}

/// <summary>
/// The mapping between an MCP server and its form, for the agent profile and the project page. Only the server whose
/// form was open is mapped; the pages save every other server as it was loaded.
/// </summary>
public static class McpServerForms
{
    /// <summary>A C# string, because "&amp;#10;" in an attribute of a rendered element would show up as text.</summary>
    public const string ArgsPlaceholder = "context7-mcp@latest\n--flag=value";

    /// <summary>http and sse servers have a URL and headers, all others a command.</summary>
    public static bool IsUrlBased(string? type) =>
        string.Equals(type, "http", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "sse", StringComparison.OrdinalIgnoreCase);

    /// <summary>The "Command / URL" text of the server table.</summary>
    public static string Target(McpServerConfig server) => IsUrlBased(server.Type)
        ? server.Url ?? ""
        : $"{server.Command} {string.Join(' ', server.Args)}".Trim();

    public static McpServerFormModel ToForm(McpServerConfig server) => new()
    {
        Name = server.Name,
        Type = IsUrlBased(server.Type) ? server.Type.ToLowerInvariant() : "stdio",
        Command = server.Command ?? "",
        Args = ArgsText(server),
        Url = server.Url ?? "",
        EnvVars = KeyValueText(server.Env),
        Headers = KeyValueText(server.Headers),
        Enabled = !server.Disabled
    };

    /// <summary>True when the server has a name and what its type needs: a URL or a command.</summary>
    public static bool IsComplete(McpServerFormModel form) =>
        !string.IsNullOrWhiteSpace(form.Name)
        && !string.IsNullOrWhiteSpace(IsUrlBased(form.Type) ? form.Url : form.Command);

    /// <summary>
    /// The server to store. <paramref name="original"/> is the server the form was opened for, null for a new one: its
    /// fields without an input are kept, and so are its arguments when their text was not edited (an argument that
    /// itself contains a line break would not survive the text).
    /// </summary>
    public static McpServerConfig ToConfig(McpServerFormModel form, McpServerConfig? original)
    {
        var urlBased = IsUrlBased(form.Type);
        return (original ?? new McpServerConfig { Name = "" }) with
        {
            Name = form.Name.Trim(),
            Type = form.Type,
            Command = urlBased || string.IsNullOrWhiteSpace(form.Command) ? null : form.Command.Trim(),
            Args = original is not null && form.Args == ArgsText(original) ? original.Args : ParseArgs(form.Args),
            Url = urlBased ? form.Url.Trim() : null,
            Env = ParseKeyValues(form.EnvVars),
            Headers = urlBased ? ParseKeyValues(form.Headers) : new Dictionary<string, string>(),
            Disabled = !form.Enabled
        };
    }

    private static string ArgsText(McpServerConfig server) => string.Join('\n', server.Args);

    private static List<string> ParseArgs(string text) => text.Split('\n')
        .Select(line => line.TrimEnd('\r'))
        .Where(line => !string.IsNullOrWhiteSpace(line))
        .ToList();

    private static string KeyValueText(IReadOnlyDictionary<string, string>? values) =>
        string.Join('\n', values?.Select(kv => $"{kv.Key}={kv.Value}") ?? []);

    private static Dictionary<string, string> ParseKeyValues(string text)
    {
        var values = new Dictionary<string, string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf('=');
            if (separator > 0)
                values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return values;
    }
}
