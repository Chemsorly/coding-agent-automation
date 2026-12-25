namespace CodingAgent.Pipeline.Services;

/// <summary>The input limits for the stack labels a project's pages send (spec 062). Pure.</summary>
public static class StackLabelRules
{
    private const int MaxCount = 20;
    private const int MaxLength = 50;

    /// <summary>The labels trimmed and without duplicates and empty ones, or why they are refused.</summary>
    public static (IReadOnlyList<string> Labels, string? Error) Normalize(IEnumerable<string?>? labels)
    {
        var clean = (labels ?? []).Select(l => l?.Trim() ?? "").Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (clean.Count > MaxCount)
            return ([], $"A repository can have at most {MaxCount} stack labels.");
        return clean.Exists(l => l.Length > MaxLength || l.Any(char.IsControl))
            ? ([], $"A stack label can have at most {MaxLength} characters and no control characters.")
            : (clean, null);
    }
}
