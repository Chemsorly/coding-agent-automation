using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.ClaudeCode;

/// <summary>
/// Spec 058 D2, req 2.6, DD7: reads the model list from Claude Code's answer to the stream-json <c>initialize</c>
/// control request. The answer lists the aliases and the full ids they resolve to, after <c>availableModels</c> and
/// organization restrictions; it makes no model call and does not check the credential (DV1). Pure.
/// </summary>
public static class ClaudeInitializeModels
{
    /// <summary>The request id the model lister sends.</summary>
    public const string RequestId = "models-1";

    /// <summary>The one stdin line that asks for the <c>initialize</c> answer.</summary>
    public const string RequestLine =
        """{"type":"control_request","request_id":"models-1","request":{"subtype":"initialize"}}""" + "\n";

    internal const string NoCredentialText =
        "No Claude credential in the pod: set claude-oauth-token or claude-api-key in the agent Secret";

    private const string DefaultAlias = "default";

    /// <summary>
    /// The models in <paramref name="line"/> when it is the <c>control_response</c> to <see cref="RequestId"/>; null
    /// for any other line. Throws <see cref="AgentModelListException"/> when the answer is an error or says no
    /// credential is present (<c>account.tokenSource: "none"</c>).
    /// </summary>
    public static IReadOnlyList<AgentModelInfo>? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains("control_response", StringComparison.Ordinal))
            return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "type") != "control_response"
                || !root.TryGetProperty("response", out var response)
                || response.ValueKind != JsonValueKind.Object
                || Text(response, "request_id") != RequestId)
                return null;

            if (Text(response, "subtype") != "success")
                throw new AgentModelListException(Text(response, "error") ?? "Claude Code refused the model request");

            if (!response.TryGetProperty("response", out var answer) || answer.ValueKind != JsonValueKind.Object)
                throw new AgentModelListException("Claude Code answered the model request without models");

            if (answer.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object
                && Text(account, "tokenSource") == "none")
                throw new AgentModelListException(NoCredentialText);

            return Models(answer);
        }
    }

    private static List<AgentModelInfo> Models(JsonElement answer)
    {
        var reported = new List<(string Value, string? Resolved, string? DisplayName)>();
        if (answer.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in models.EnumerateArray())
            {
                if (m.ValueKind == JsonValueKind.Object && Text(m, "value") is { Length: > 0 } value)
                    reported.Add((value, Text(m, "resolvedModel"), Text(m, "displayName")));
            }
        }

        var result = new List<AgentModelInfo>();
        var listed = new HashSet<string>(StringComparer.Ordinal);

        // The aliases, labelled with what they resolve to; "default" means what "auto" means (req 1.2).
        foreach (var (value, resolved, displayName) in reported.Where(r => r.Value != DefaultAlias))
        {
            if (listed.Add(value))
                result.Add(Info(value, resolved is null ? displayName : $"{displayName ?? value} → {resolved}"));
        }

        // Then each full id once, labelled with the alias's display name; "default" last, so an alias names it first.
        foreach (var (_, resolved, displayName) in reported.Where(r => r.Value != DefaultAlias)
                     .Concat(reported.Where(r => r.Value == DefaultAlias)))
        {
            if (resolved is { Length: > 0 } && listed.Add(resolved))
                result.Add(Info(resolved, displayName));
        }

        return result;
    }

    private static AgentModelInfo Info(string id, string? label) => new() { ModelId = id, Description = label ?? "" };

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
