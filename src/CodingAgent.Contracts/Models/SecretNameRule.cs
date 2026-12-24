using System.Text.RegularExpressions;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// The rule for secret names. A secret is passed to setup commands as an environment variable, so a shell must be
/// able to read its name.
/// </summary>
public static class SecretNameRule
{
    // \z, not $: $ also matches before a final line break.
    private static readonly Regex Pattern = new(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.Compiled, matchTimeout: TimeSpan.FromSeconds(1));

    /// <summary>
    /// True when <paramref name="name"/> starts with a letter or underscore and contains only letters, digits and
    /// underscores. Null and the empty string are no names.
    /// </summary>
    public static bool IsValid(string? name) => name is not null && Pattern.IsMatch(name);
}
