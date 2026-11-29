using System.Text.Json;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.ModelListing;

/// <summary>
/// Spec 058 DD7, req 2.5: parses <c>kiro-cli chat --list-models --format json</c>: entries from
/// <c>models[].model_id</c>, labelled with <c>description</c>. Pure.
/// </summary>
internal static class KiroModelListParser
{
    /// <summary>The models in <paramref name="json"/>. Throws <see cref="JsonException"/> on invalid JSON.</summary>
    public static IReadOnlyList<AgentModelInfo> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var models = new List<AgentModelInfo>();
        if (!doc.RootElement.TryGetProperty("models", out var modelsArray))
            return models;

        foreach (var m in modelsArray.EnumerateArray())
        {
            models.Add(new AgentModelInfo
            {
                ModelId = m.GetProperty("model_id").GetString() ?? "",
                Description = m.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                RateMultiplier = m.TryGetProperty("rate_multiplier", out var r) ? r.GetDouble() : 1.0
            });
        }

        return models;
    }
}
