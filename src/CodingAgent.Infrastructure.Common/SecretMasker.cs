namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Masks known secret values in output text. Values shorter than 4 characters are not masked
/// to avoid excessive false-positive redaction. The values <c>true</c> and <c>false</c> are not
/// masked either: they hide nothing and are everyday words.
/// </summary>
public static class SecretMasker
{
    /// <summary>
    /// Replaces all secret values (≥ 4 characters) in <paramref name="output"/> with <c>***</c>.
    /// </summary>
    public static string Mask(string output, IEnumerable<KeyValuePair<string, string>> secrets)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(secrets);

        // Longest first: a value that is part of a longer one would otherwise leave the rest of the longer one readable.
        foreach (var (_, value) in secrets.Where(s => IsMasked(s.Value)).OrderByDescending(s => s.Value.Length))
            output = output.Replace(value, "***");
        return output;
    }

    /// <summary>Whether a value is hidden: long enough, and not a plain yes/no setting, which would hide an everyday word.</summary>
    private static bool IsMasked(string value) =>
        value.Length >= 4
        && !string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
}
