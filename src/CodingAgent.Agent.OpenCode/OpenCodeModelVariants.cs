using System.Text;
using System.Text.Json;

namespace CodingAgent.Agent.OpenCode;

/// <summary>
/// The variant names (OpenCode's effort) of each model in the output of <c>opencode models &lt;provider&gt; --verbose</c>:
/// a <c>provider/model</c> line followed by the model as a JSON object, whose <c>variants</c> object maps each variant
/// name to the options it overlays (DeepSeek: <c>{"low": {"reasoningEffort": "low"}, …}</c>). Only the names are read. A variant the config switches off (<c>"disabled": true</c>) is not listed by OpenCode.
/// Pure; output it cannot read ends the parse with what it has read so far.
/// </summary>
public static class OpenCodeModelVariants
{
    private static readonly JsonReaderOptions ReaderOptions = new() { MaxDepth = 64 };

    /// <summary>The variant names by <c>provider/model</c>, in the order the output lists them.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(output);
        var position = 0;
        while (TryReadHeader(bytes, ref position, out var name))
        {
            var reader = new Utf8JsonReader(bytes.AsSpan(position), ReaderOptions);
            JsonDocument doc;
            try
            {
                if (!JsonDocument.TryParseValue(ref reader, out doc!))
                    break;
            }
            catch (JsonException)
            {
                break;
            }

            using (doc)
                result[name] = Variants(doc.RootElement);
            position += (int)reader.BytesConsumed;
        }

        return result;
    }

    /// <summary>Reads the next non-blank line as a model name; false at the end or when the line is not one.</summary>
    private static bool TryReadHeader(byte[] bytes, ref int position, out string name)
    {
        name = "";
        while (position < bytes.Length && bytes[position] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            position++;
        if (position >= bytes.Length)
            return false;

        var end = Array.IndexOf(bytes, (byte)'\n', position);
        if (end < 0)
            return false;
        var line = Encoding.UTF8.GetString(bytes, position, end - position).Trim();
        position = end + 1;
        if (line.Length == 0 || line[0] == '{' || line.IndexOf('/', StringComparison.Ordinal) <= 0 || line.Contains(' ', StringComparison.Ordinal))
            return false;
        name = line;
        return true;
    }

    private static List<string> Variants(JsonElement model)
    {
        if (model.ValueKind != JsonValueKind.Object
            || !model.TryGetProperty("variants", out var variants)
            || variants.ValueKind != JsonValueKind.Object)
            return [];
        return variants.EnumerateObject()
            .Where(v => v.Value.ValueKind == JsonValueKind.Object)
            .Select(v => v.Name)
            .ToList();
    }
}
