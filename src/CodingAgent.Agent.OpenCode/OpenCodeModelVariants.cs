using System.Text.Json;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// The variant names (OpenCode's effort) of each model in the OpenCode v2 server's model list (<c>GET /api/model</c>):
/// <c>{"data": [{"providerID": "opencode-go", "id": "deepseek-v4.1-flash", "variants": [{"id": "low", "settings": {…}}, …]}, …]}</c>.
/// Only the model references and the variant IDs are read: the list also carries each provider's settings, API keys
/// included. A variant the config switches off is not listed by OpenCode. Pure; a body it cannot read gives nothing.
/// </summary>
public static class OpenCodeModelVariants
{
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 64 };

    /// <summary>The variant IDs by <c>provider/model</c>, in the order the list gives them.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json, ReadOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var models)
                || models.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var model in models.EnumerateArray())
            {
                if (String(model, "providerID") is { } provider && String(model, "id") is { } id)
                    result.TryAdd($"{provider}/{id}", Variants(model));
            }
        }
        catch (JsonException)
        {
            // Not the model list (an error page, a truncated body): no variants.
        }

        return result;
    }

    private static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static List<string> Variants(JsonElement model)
    {
        if (!model.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
            return [];
        return variants.EnumerateArray()
            .Select(v => String(v, "id"))
            .OfType<string>()
            .ToList();
    }
}
