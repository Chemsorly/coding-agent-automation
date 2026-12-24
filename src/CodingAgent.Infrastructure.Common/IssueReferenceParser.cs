using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Extracts issue references from PR/MR title and description text.
/// Provides these parsing modes:
/// <list type="bullet">
///   <item><see cref="ParseClosingKeywords"/> — base closing keywords (Closes/Fixes/Resolves #N, GitLab-compatible base forms)</item>
///   <item><see cref="ParseAllClosingKeywords"/> — all closing keyword forms from both GitLab and GitHub (base forms + closed/fixed/resolved/close/fix/resolve + GH-N in keyword context)</item>
///   <item><see cref="ParseIssueReferences"/> — all GitHub patterns (closing keywords with all verb forms, GH-N, cross-repo, simple #N)</item>
///   <item><see cref="ParseIssueUrls"/> — full GitHub issue URLs (https://github.com/owner/repo/issues/N)</item>
///   <item><see cref="ParseQualifiedClosingReferences"/> — closing keywords followed by a reference that names its repository (owner/repo#N or a GitHub or GitLab issue URL)</item>
/// </list>
/// </summary>
public static class IssueReferenceParser
{
    // GitHub closing keywords: close/closes/closed, fix/fixes/fixed, resolve/resolves/resolved + #N or GH-N
    private static readonly Regex GitHubClosingKeywordPattern = new(
        @"(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s+(?:#|GH-)(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // GitLab closing keywords: Closes/Fixes/Resolves + #N only (base forms)
    private static readonly Regex GitLabClosingKeywordPattern = new(
        @"(?:Closes|Fixes|Resolves)\s+#(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // A closing keyword (all verb forms) followed by a reference that names its repository:
    // an issue URL (GitHub /issues/N, GitLab /-/issues/N or /-/work_items/N) or owner/repo#N (GitLab subgroups too).
    private const string ClosingKeywordPrefix = @"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s+";
    private const string IssueUrlReference = @"(?<url>https?://[^\s<>()\[\]#?]+?/(?:issues|work_items)/[0-9]+)(?![\w-])";
    private const string PathReference = @"(?<path>[\w\-\.]+(?:/[\w\-\.]+)+)#(?<number>[0-9]+)(?!\w)";

    private static readonly Regex QualifiedClosingReferencePattern = new(
        ClosingKeywordPrefix + "(?:" + IssueUrlReference + "|" + PathReference + ")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // Cross-repo references: owner/repo#N
    private static readonly Regex CrossRepoPattern = new(
        @"[\w\-\.]+/[\w\-\.]+#(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // GH-N references
    private static readonly Regex GhPattern = new(
        @"\bGH-(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // Simple #N references (not preceded by &, word chars, or /)
    private static readonly Regex SimpleHashPattern = new(
        @"(?<![&\w/])#(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    // Full GitHub issue URLs: https://github.com/owner/repo/issues/N
    // Deliberately does NOT match /pull/N, /commit/, /tree/, /blob/, or raw.githubusercontent.com
    private static readonly Regex GitHubIssueUrlPattern = new(
        @"https?://(?:www\.)?github\.com/[\w\-\.]+/[\w\-\.]+/issues/(\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    /// <summary>
    /// Parses text for base closing keyword patterns (Closes/Fixes/Resolves #N) and adds
    /// matched issue numbers to the provided set. Used by GitLab provider.
    /// </summary>
    public static void ParseClosingKeywords(string? text, HashSet<string> issueNumbers)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            foreach (Match match in GitLabClosingKeywordPattern.Matches(text))
            {
                issueNumbers.Add(match.Groups[1].Value);
            }
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }
    }

    /// <summary>
    /// Parses text for all closing keyword forms from both GitLab and GitHub patterns and adds
    /// matched issue numbers to the provided set.
    /// <para>
    /// Covers: <c>Closes/Fixes/Resolves #N</c> (GitLab base forms) and all GitHub verb forms
    /// (<c>close/closes/closed</c>, <c>fix/fixes/fixed</c>, <c>resolve/resolves/resolved</c>)
    /// with <c>#N</c> or <c>GH-N</c> in the keyword context.
    /// </para>
    /// <para>
    /// Does NOT match standalone <c>GH-N</c>, cross-repo references (<c>owner/repo#N</c>),
    /// or plain <c>#N</c> mentions — use <see cref="ParseIssueReferences"/> for those.
    /// </para>
    /// </summary>
    public static void ParseAllClosingKeywords(string? text, HashSet<string> issueNumbers)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            foreach (Match match in GitLabClosingKeywordPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }

        try
        {
            foreach (Match match in GitHubClosingKeywordPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }
    }

    /// <summary>
    /// Returns the references after a closing keyword that name their repository, in order of appearance:
    /// <c>owner/repo#N</c>, and issue URLs with <c>/issues/N</c>, <c>/-/issues/N</c> or <c>/-/work_items/N</c>.
    /// A bare <c>#N</c> is not returned; <see cref="ParseAllClosingKeywords"/> reads it. A reference says nothing
    /// about which tracker it means until <see cref="QualifiedIssueReference.PointsTo"/> compares it with one.
    /// </summary>
    public static IReadOnlyList<QualifiedIssueReference> ParseQualifiedClosingReferences(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var references = new List<QualifiedIssueReference>();
        try
        {
            foreach (Match match in QualifiedClosingReferencePattern.Matches(text))
            {
                if (match.Groups["path"].Success)
                    references.Add(new(null, match.Groups["path"].Value, match.Groups["number"].Value));
                else if (TryParseIssueUrl(match.Groups["url"].Value, out var issue))
                    references.Add(issue);
            }
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }

        return references;
    }

    /// <summary>
    /// Reads an issue web URL of GitHub (<c>/owner/repo/issues/N</c>) or GitLab
    /// (<c>/group/project/-/issues/N</c> or <c>/-/work_items/N</c>). Returns false for anything else.
    /// </summary>
    public static bool TryParseIssueUrl(string? url, [NotNullWhen(true)] out QualifiedIssueReference? issue)
    {
        issue = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return false;

        // The repository path, GitLab's "-" separator, "issues" or "work_items", and the number.
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 4 || segments[^2] is not ("issues" or "work_items"))
            return false;

        var number = segments[^1];
        var pathLength = segments[^3] == "-" ? segments.Length - 3 : segments.Length - 2;
        if (pathLength < 2 || !number.All(char.IsAsciiDigit))
            return false;

        issue = new QualifiedIssueReference(uri.Authority, string.Join('/', segments[..pathLength]), number);
        return true;
    }

    /// <summary>
    /// Parses text for all GitHub issue reference patterns and adds found issue numbers to the set.
    /// Recognizes: #N, owner/repo#N, GH-N, closes/fixes/resolves #N (all verb forms, case-insensitive).
    /// </summary>
    public static void ParseIssueReferences(string? text, HashSet<string> issueNumbers)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            foreach (Match match in GitHubClosingKeywordPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* regex timeout — skip this pattern */ }

        try
        {
            foreach (Match match in CrossRepoPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* regex timeout — skip this pattern */ }

        try
        {
            foreach (Match match in GhPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* regex timeout — skip this pattern */ }

        try
        {
            foreach (Match match in SimpleHashPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* regex timeout — skip this pattern */ }
    }

    /// <summary>
    /// Returns the numbers of the issues that <paramref name="text"/> mentions as <c>#N</c> or <c>GH-N</c>, in order
    /// of first appearance, without duplicates. <c>owner/repo#N</c> and issue URLs are not returned, because they may
    /// point at another repository. Used for the optional linked-issue context of implementation runs.
    /// </summary>
    public static IReadOnlyList<string> ParseMentionedIssueNumbersInOrder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();

        var matches = new List<(int Index, string Number)>();
        try
        {
            foreach (Match match in SimpleHashPattern.Matches(text))
                matches.Add((match.Index, match.Groups[1].Value));
            foreach (Match match in GhPattern.Matches(text))
                matches.Add((match.Index, match.Groups[1].Value));
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var numbers = new List<string>();
        foreach (var (_, number) in matches.OrderBy(m => m.Index))
        {
            if (seen.Add(number))
                numbers.Add(number);
        }
        return numbers;
    }

    /// <summary>
    /// Parses text for GitHub issue URL references and adds matched issue numbers to the set.
    /// Recognizes: <c>https://github.com/owner/repo/issues/N</c> (HTTP and HTTPS, optional <c>www.</c> prefix).
    /// <para>
    /// Does NOT match pull request URLs (<c>/pull/N</c>), commit URLs (<c>/commit/</c>),
    /// tree/blob links, or <c>raw.githubusercontent.com</c> URLs.
    /// </para>
    /// </summary>
    public static void ParseIssueUrls(string? text, HashSet<string> issueNumbers)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            foreach (Match match in GitHubIssueUrlPattern.Matches(text))
                issueNumbers.Add(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException) { /* adversarial input — return partial results */ }
    }
}
