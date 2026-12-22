using System.Text.Json;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace CodingAgent.Kubernetes;

/// <summary>
/// Loads and resolves <see cref="JobTemplate"/> entries from a YAML or JSON file (ConfigMap-mounted).
/// Templates are keyed by normalized (sorted, trimmed) label set for O(1) lookup.
/// Supports both YAML (.yaml/.yml) and JSON (.json) — YAML is the primary format for K8s-native readability.
/// </summary>
public sealed class JobTemplateStore
{
    /// <summary>JSON serializer options used for deserializing job-templates.json (legacy/fallback).</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        // In the pass-through fields, unquoted numbers and booleans get their type and quoted ones stay text.
        .WithAttemptingUnquotedStringTypeDeserialization()
        .Build();

    private readonly Dictionary<string, JobTemplate> _templates;

    private JobTemplateStore(Dictionary<string, JobTemplate> templates)
    {
        _templates = templates;
    }

    /// <summary>
    /// Creates an empty store with no templates. Used in non-k8s modes where
    /// JobTemplateStore must be registered in DI but is never used for dispatch.
    /// </summary>
    public static JobTemplateStore CreateEmpty() => new(new Dictionary<string, JobTemplate>());

    /// <summary>Configuration key for the job templates file path.</summary>
    internal const string JobTemplatesPathConfigKey = "WorkDistribution:JobTemplatesPath";

    /// <summary>Default ConfigMap mount path for the job templates file.</summary>
    internal const string DefaultJobTemplatesPath = "/app/config/job-templates.yaml";

    /// <summary>
    /// Loads a <see cref="JobTemplateStore"/> from configuration. Reads
    /// <c>WorkDistribution:JobTemplatesPath</c> (default <c>/app/config/job-templates.yaml</c>).
    /// When the file is absent, writes one log line at <paramref name="missingFileLevel"/> using
    /// <paramref name="missingFileMessageTemplate"/> (which must include a <c>{Path}</c> placeholder)
    /// and returns <see cref="CreateEmpty"/>. Otherwise delegates to <see cref="LoadFromFile"/>.
    /// </summary>
    public static JobTemplateStore LoadFromConfiguration(
        IConfiguration configuration,
        LogEventLevel missingFileLevel,
        string missingFileMessageTemplate)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(missingFileMessageTemplate);
        var templatesPath = configuration.GetValue<string>(JobTemplatesPathConfigKey) ?? DefaultJobTemplatesPath;
        if (!File.Exists(templatesPath))
        {
            Log.Write(missingFileLevel, missingFileMessageTemplate, templatesPath);
            return CreateEmpty();
        }
        return LoadFromFile(templatesPath);
    }

    /// <summary>
    /// Loads templates from a YAML string. Normalizes labels for lookup.
    /// Duplicate label sets: last entry wins.
    /// </summary>
    /// <exception cref="YamlDotNet.Core.YamlException">Thrown if YAML is malformed.</exception>
    public static JobTemplateStore LoadFromYaml(string yaml)
    {
        var dtos = YamlDeserializer.Deserialize<List<JobTemplateYamlDto>>(yaml);
        if (dtos is null)
        {
            Log.Error("Deserialized job templates list is null from YAML input");
            throw new InvalidOperationException("Deserialized job templates list is null");
        }

        var templates = dtos.Select(dto => dto.ToJobTemplate()).ToList();
        return BuildLookup(templates);
    }

    /// <summary>
    /// Loads templates from a JSON string. Normalizes labels for lookup.
    /// Duplicate label sets: last entry wins.
    /// </summary>
    /// <exception cref="JsonException">Thrown if JSON is malformed.</exception>
    public static JobTemplateStore LoadFromJson(string json)
    {
        var list = JsonSerializer.Deserialize<List<JobTemplate>>(json, JsonOptions);
        if (list is null)
        {
            Log.Error("Deserialized job templates list is null from JSON input");
            throw new JsonException("Deserialized job templates list is null");
        }

        return BuildLookup(list);
    }

    /// <summary>
    /// Loads templates from a file path. Auto-detects format from extension (.yaml/.yml → YAML, .json → JSON).
    /// Fails fast if file does not exist.
    /// </summary>
    /// <exception cref="FileNotFoundException">Thrown if file does not exist.</exception>
    /// <exception cref="JsonException">Thrown if JSON content is malformed.</exception>
    /// <exception cref="YamlDotNet.Core.YamlException">Thrown if YAML content is malformed.</exception>
    public static JobTemplateStore LoadFromFile(string filePath)
    {
        // NOTE: This method intentionally does NOT use JsonFileReader.TryReadJsonFileAsync.
        // It is a fail-fast factory method — a missing or malformed templates file is a
        // startup configuration error, not a runtime null-return condition. Callers rely on
        // FileNotFoundException / JsonException / YamlException being thrown so that the
        // host can surface a clear startup failure rather than silently running with no templates.
        if (!File.Exists(filePath))
        {
            Log.Error("Job templates file not found: {FilePath}", filePath);
            throw new FileNotFoundException($"Job templates file not found: {filePath}", filePath);
        }

        var content = File.ReadAllText(filePath);
        var ext = Path.GetExtension(filePath).ToLowerInvariant();

        return ext switch
        {
            ".yaml" or ".yml" => LoadFromYaml(content),
            ".json" => LoadFromJson(content),
            _ => LoadFromYaml(content) // default to YAML for extensionless or unknown
        };
    }

    /// <summary>
    /// Resolves a template by agent selector. Normalizes the selector before lookup.
    /// Returns null if no template matches.
    /// </summary>
    public JobTemplate? Resolve(string agentSelector)
    {
        var key = NormalizeLabels(agentSelector);
        return _templates.TryGetValue(key, out var template) ? template : null;
    }

    /// <summary>
    /// Returns the max concurrent pod count for a selector. Returns 0 if no template matches or value is 0 (no limit).
    /// </summary>
    public int GetMaxConcurrent(string agentSelector)
    {
        var template = Resolve(agentSelector);
        return template?.MaxConcurrent ?? 0;
    }

    /// <summary>
    /// Returns all loaded templates as a read-only collection.
    /// </summary>
    public IReadOnlyCollection<JobTemplate> GetAllTemplates()
    {
        return _templates.Values.ToList().AsReadOnly();
    }

    /// <summary>
    /// Every template's normalized key and its <c>providerType</c> (spec 053 DD4). An unset <c>providerType</c> stays an
    /// empty string, which names no tool. Empty when no templates are loaded.
    /// </summary>
    public IReadOnlyDictionary<string, string> ToolsByKey() =>
        _templates.ToDictionary(t => t.Key, t => t.Value.ProviderType ?? "", StringComparer.Ordinal);

    /// <summary>
    /// Every template's normalized key and its Helm <c>maxConcurrent</c> (spec 057; 0 = no Helm limit). Holds every
    /// deployed key, so a UI limit on a template without a Helm limit still applies. Empty when no templates are loaded.
    /// </summary>
    public IReadOnlyDictionary<string, int> MaxConcurrentByKey() =>
        _templates.ToDictionary(t => t.Key, t => t.Value.MaxConcurrent, StringComparer.Ordinal);

    /// <summary>
    /// Normalizes a comma-separated label string: splits, trims, sorts, re-joins.
    /// </summary>
    public static string NormalizeLabels(string labels)
    {
        if (string.IsNullOrWhiteSpace(labels))
            return "";

        var parts = labels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Array.Sort(parts, StringComparer.Ordinal);
        return string.Join(",", parts);
    }

    private static JobTemplateStore BuildLookup(List<JobTemplate> templates)
    {
        var dict = new Dictionary<string, JobTemplate>(StringComparer.Ordinal);
        foreach (var template in templates)
        {
            if (string.IsNullOrWhiteSpace(template.Image))
            {
                Log.Error("Job template '{Labels}' has empty Image — each template must specify a container image", template.Labels);
                throw new InvalidOperationException(
                    $"Job template '{template.Labels}' has empty Image — each template must specify a container image");
            }

            var key = NormalizeLabels(template.Labels);
            dict[key] = template;
        }
        return new JobTemplateStore(dict);
    }
}

/// <summary>
/// YAML-friendly DTO for deserialization. Maps to <see cref="JobTemplate"/> after conversion.
/// Uses simple types that YamlDotNet can natively deserialize (no JsonElement).
/// Pass-through fields (initContainers, podSecurityContext, tolerations, affinity) are deserialized as
/// object graphs and converted to JsonElement for downstream k8s API compatibility.
/// </summary>
internal sealed class JobTemplateYamlDto
{
    public string Labels { get; set; } = "";
    public string Image { get; set; } = "";
    public string ImagePullPolicy { get; set; } = "Always";
    public string ProviderType { get; set; } = "";
    public int MaxConcurrent { get; set; }
    public JobTemplateResourcesYamlDto? Resources { get; set; }
    public Dictionary<string, object>? PodSecurityContext { get; set; }
    public Dictionary<string, string>? NodeSelector { get; set; }
    public List<object>? InitContainers { get; set; }
    public List<object>? Tolerations { get; set; }
    public Dictionary<string, object>? Affinity { get; set; }

    public JobTemplate ToJobTemplate()
    {
        return new JobTemplate
        {
            Labels = Labels,
            Image = Image,
            ImagePullPolicy = ImagePullPolicy,
            ProviderType = ProviderType,
            MaxConcurrent = MaxConcurrent,
            Resources = Resources?.ToResources(),
            PodSecurityContext = ToJsonElement(PodSecurityContext),
            NodeSelector = NodeSelector,
            InitContainers = ToJsonElement(InitContainers),
            Tolerations = ToJsonElement(Tolerations),
            Affinity = ToJsonElement(Affinity)
        };
    }

    private static JsonElement? ToJsonElement(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value);
}

internal sealed class JobTemplateResourcesYamlDto
{
    public Dictionary<string, string>? Requests { get; set; }
    public Dictionary<string, string>? Limits { get; set; }

    public JobTemplateResources ToResources() => new()
    {
        Requests = Requests,
        Limits = Limits
    };
}
