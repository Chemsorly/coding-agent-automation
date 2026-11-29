using System.Text.Json;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// Spec 058 D3, D4, req 2.7, DD7: the models an OpenCode config defines: <c>{provider id}/{model id}</c> for each key of
/// each <c>provider.&lt;id&gt;.models</c> map, labelled with the model's <c>name</c>. No other property is read — the
/// config holds the LLM providers' API keys, base URLs and headers — and no error text quotes the config. Pure.
/// </summary>
public static class OpenCodeConfigModels
{
    internal const string NoModelsText = "The OpenCode config defines no models under provider.<id>.models";
    internal const string InvalidJsonText = "The OpenCode config is not valid JSON";

    // OpenCode accepts JSONC; comments and trailing commas are allowed as OpenCodeConfigFile allows them.
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        MaxDepth = 32,
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// The models <paramref name="json"/> defines. Throws <see cref="AgentModelListException"/> for invalid JSON or a
    /// config without models.
    /// </summary>
    public static IReadOnlyList<AgentModelInfo> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, ReadOptions);
        }
        catch (JsonException)
        {
            throw new AgentModelListException(InvalidJsonText);
        }

        var models = new List<AgentModelInfo>();
        using (doc)
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("provider", out var providers)
                && providers.ValueKind == JsonValueKind.Object)
            {
                foreach (var provider in providers.EnumerateObject())
                    AddModels(models, provider);
            }
        }

        if (models.Count == 0)
            throw new AgentModelListException(NoModelsText);
        return models;
    }

    private static void AddModels(List<AgentModelInfo> models, JsonProperty provider)
    {
        if (provider.Value.ValueKind != JsonValueKind.Object
            || !provider.Value.TryGetProperty("models", out var providerModels)
            || providerModels.ValueKind != JsonValueKind.Object)
            return;

        foreach (var model in providerModels.EnumerateObject())
        {
            var name = model.Value.ValueKind == JsonValueKind.Object
                && model.Value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString()
                    : null;
            models.Add(new AgentModelInfo { ModelId = $"{provider.Name}/{model.Name}", Description = name ?? "" });
        }
    }
}
