using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;

namespace CodingAgent.Api.Mcp;

/// <summary>
/// Reads tool arguments a model can get wrong. What the SDK itself fails to read gets the caller only "An error occurred" and
/// logs an error here, so a model could not correct the call. Hence <see cref="DemandTypes"/> runs before the SDK reads them,
/// and values with a fixed set of names or a format arrive as text.
/// </summary>
internal static class McpArguments
{
    private const string IntegerType = "integer";

    /// <summary>
    /// Refuses a call that leaves out a required argument or sends one of a JSON type the tool's
    /// <paramref name="schema"/> does not list, for example the issue number 123 instead of "123".
    /// </summary>
    public static void DemandTypes(JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
            {
                if (arguments?.ContainsKey(name) != true)
                    throw new McpException($"{name} is required.");
            }
        }

        if (arguments is null || !schema.TryGetProperty("properties", out var properties))
            return;
        foreach (var (name, value) in arguments)
        {
            if (properties.TryGetProperty(name, out var property) && !HasListedType(property, value))
                throw new McpException($"{name} has the wrong type; it must be {Types(property)}.");
        }
    }

    private static bool HasListedType(JsonElement schema, JsonElement value)
    {
        if (!schema.TryGetProperty("type", out var type))
            return true;
        var listed = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()) : [type.GetString()];
        if (!listed.Any(t => IsType(value, t)))
            return false;
        return value.ValueKind != JsonValueKind.Array || !schema.TryGetProperty("items", out var items)
            || value.EnumerateArray().All(item => HasListedType(items, item));
    }

    private static bool IsType(JsonElement value, string? type) => value.ValueKind switch
    {
        JsonValueKind.String => type == "string",
        JsonValueKind.Number => type == "number" || (type == IntegerType && value.TryGetInt32(out _)),
        JsonValueKind.True or JsonValueKind.False => type == "boolean",
        JsonValueKind.Array => type == "array",
        JsonValueKind.Object => type == "object",
        JsonValueKind.Null => type == "null",
        _ => false,
    };

    /// <summary>How the refusal names the types: "a string", "an array of strings", "an integer".</summary>
    private static string Types(JsonElement schema)
    {
        var type = schema.GetProperty("type");
        var names = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()!).ToList() : [type.GetString()!];
        // An integer argument also takes digits in quotes; "null" is the same as leaving the argument out.
        var name = names.Contains(IntegerType) ? IntegerType : names.First(n => n != "null");
        return name switch
        {
            "array" => "an array of strings",
            IntegerType => "an integer",
            _ => "a " + name,
        };
    }

    /// <summary>The named values of an enum argument, or null when none are given. Numbers are not accepted as names.</summary>
    public static TEnum[]? Names<TEnum>(string[]? values, string argument) where TEnum : struct, Enum
    {
        if (values is not { Length: > 0 })
            return null;
        var names = Enum.GetNames<TEnum>();
        return [.. values.Select(value =>
            names.FirstOrDefault(n => string.Equals(n, value?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name
                ? Enum.Parse<TEnum>(name)
                : throw new McpException($"{argument}: use one or more of {string.Join(", ", names)}."))];
    }

    /// <summary>A point in time in UTC, or null when none is given. Text without an offset is UTC.</summary>
    public static DateTimeOffset? Time(string? value, string argument)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : throw new McpException($"{argument} must be an ISO 8601 time, for example 2026-01-31T08:00:00Z.");
    }
}
