using System.Text.Json;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// One-line summary of a tool call's arguments for the agent's output line (<c>▶ tool: …</c>): every string,
/// number and boolean argument as <c>key=value</c> in the order given, secret shapes redacted, cut to
/// <see cref="MaxLength"/> characters. Objects, arrays and nulls are left out; a multi-line string keeps its
/// first line. Used for MCP tool calls and for OpenCode tools that have no title.
/// </summary>
public static class ToolCallSummary
{
    /// <summary>Summaries are cut to this many characters, after redaction.</summary>
    public const int MaxLength = 200;

    /// <summary>The summary of <paramref name="input"/>, or null when it is not an object or has no scalar argument.</summary>
    public static string? FormatArguments(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            return null;

        var parts = new List<string>();
        foreach (var property in input.EnumerateObject())
        {
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => FirstLine(property.Value.GetString()),
                JsonValueKind.Number => property.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
            if (value is not null)
                parts.Add($"{property.Name}={value}");
        }

        if (parts.Count == 0)
            return null;

        // Redact before cutting, so a secret that straddles the cut is never half-shown.
        // TODO [WARNING] Secret redaction is incomplete for multi-word secret values: SecretPatternRedactor's key/value regex uses \S+, so it replaces only the first whitespace-delimited token, leaving the rest (e.g. "correct horse battery staple") visible in run output and logs.
        var text = SecretPatternRedactor.Redact(string.Join(", ", parts));
        return text.Length <= MaxLength ? text : text[..MaxLength] + "…";
    }

    private static string FirstLine(string? value) =>
        (value ?? string.Empty).ReplaceLineEndings("\n").Split('\n')[0].Trim();
}
