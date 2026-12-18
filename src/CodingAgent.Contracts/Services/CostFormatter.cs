using System.Globalization;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Formats cost and token values for human-readable display.
/// All formatting uses invariant culture to ensure consistent output (dot as decimal separator)
/// regardless of the server's thread culture.
/// </summary>
public static class CostFormatter
{
    /// <summary>Formats a cost value as "$0.03", "&lt;$0.01" for a positive cost below half a cent, or "—" if null/zero.</summary>
    public static string FormatCost(decimal? cost)
    {
        if (cost is null or <= 0m) return "—";
        if (cost.Value < 0.005m) return "<$0.01";
        return string.Create(CultureInfo.InvariantCulture, $"${cost.Value:F2}");
    }

    /// <summary>Formats a token count as "12.4K" or "1.2M", or "—" if zero.</summary>
    public static string FormatTokens(long tokens)
    {
        if (tokens <= 0) return "—";
        if (tokens >= 1_000_000) return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:F1}M");
        if (tokens >= 1_000) return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000.0:F1}K");
        return tokens.ToString(CultureInfo.InvariantCulture);
    }
}
