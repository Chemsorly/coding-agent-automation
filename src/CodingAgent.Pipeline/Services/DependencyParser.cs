using System.Text.RegularExpressions;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// A dependency reference extracted from an issue body.
/// Either a bare issue number in the same tracker (<see cref="NumberRef"/>)
/// or a full issue URL targeting a specific tracker (<see cref="UrlRef"/>).
/// </summary>
public abstract record DependencyRef; // NOSONAR S2094 — base of a closed record hierarchy; derived records carry the data

/// <summary>A numeric dependency reference (e.g., <c>#42</c>).</summary>
public sealed record NumberRef(int Number) : DependencyRef;

/// <summary>
/// A URL dependency reference (e.g., <c>https://github.com/acme/api/issues/40</c>).
/// Indicates the dependency lives in a specific external tracker.
/// </summary>
public sealed record UrlRef(string Url) : DependencyRef;

/// <summary>
/// Extracts issue dependency references from issue body text.
/// Recognizes patterns: "Blocked by #N", "Depends on #N", "Requires #N", "After #N".
/// Also handles identifiers without # prefix when they contain letters (e.g., "Depends on PROJ-123").
/// Also handles full GitHub and GitLab issue URLs (e.g., "Blocked by https://github.com/org/repo/issues/40").
/// Word boundary prevents false positives from words ending in keywords (e.g., "hereafter #123").
/// Dependency phrases inside inline code spans, fenced code blocks (``` and ~~~) and blockquote
/// lines (including lazy continuation lines) are ignored: they are examples, not declarations.
/// A quoted example in plain prose is still matched. Machine-written dependency lines
/// (e.g., <c>Depends on #42</c>) are plain text and stay matched.
/// </summary>
public static class DependencyParser
{
    /// <summary>
    /// Replaces characters of ignored Markdown regions. A non-whitespace, non-word sentinel is
    /// required: blanking with spaces would let the regex's <c>\s+</c> join a keyword on one side
    /// of a region to a reference on the other side.
    /// </summary>
    private const char MaskCharacter = '\u0000';

    // Group 1: GitHub issue URL (https://github.com/{owner}/{repo}/issues/{number})
    // Group 2: GitLab issue URL (https://gitlab.com/{namespace}/{subgroup...}/{project}/-/issues/{number}, or /-/work_items/{number})
    // Group 3: #digits pattern
    // Group 4: alphanumeric identifier (e.g., PROJ-123)
    // The URL alternatives are matched before the short-form alternatives so a URL like
    // "https://github.com/acme/repo/issues/40" is captured by group 1 rather than being
    // partially matched by group 3 (which would only see the trailing "#40" if present).
    private static readonly Regex DependencyPattern = new(
        @"\b(?:blocked\s+by|depends\s+on|requires|after)\s+" +
        @"(?:" +
            @"(https://github\.com/[^/\s]+/[^/\s]+/issues/\d+)" +   // Group 1: GitHub issue URL
            @"|" +
            @"(https://gitlab\.com/(?!groups/)[^/\s]+(?:/[^/\s]+)+/-/(?:issues|work_items)/\d+)" + // Group 2: GitLab issue URL
            @"|" +
            @"#(\d+)" +                                               // Group 3: #digits
            @"|" +
            @"([A-Za-z][\w-]*)" +                                     // Group 4: alpha identifier (e.g., PROJ-123)
        @")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        matchTimeout: TimeSpan.FromSeconds(2));

    /// <summary>
    /// Parses the issue body and returns unique dependency references.
    /// Returns numeric references (<see cref="NumberRef"/>) for <c>#N</c> patterns and
    /// URL references (<see cref="UrlRef"/>) for full GitHub/GitLab issue URLs.
    /// Markdown code spans, fenced code blocks and blockquote lines are ignored, so example text
    /// in an issue body does not declare a dependency. Returns an empty list on any error
    /// (including regex timeout on adversarial input).
    /// </summary>
    /// <param name="body">The issue body text (may be null or empty).</param>
    /// <param name="selfIdentifier">Optional issue number to exclude self-references (numeric only).</param>
    /// <returns>Unique dependency references found in the body.</returns>
    public static IReadOnlyList<DependencyRef> Parse(string? body, int? selfIdentifier = null)
    {
        if (string.IsNullOrEmpty(body))
            return Array.Empty<DependencyRef>();

        var seenNumbers = new HashSet<int>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<DependencyRef>();

        try
        {
            var maskedBody = MaskIgnoredRegions(body);
            foreach (var match in DependencyPattern.Matches(maskedBody)
                         .Where(m => !IsTruncatedByMask(m, maskedBody)))
            {
                AddMatch(match, selfIdentifier, seenNumbers, seenUrls, results);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Adversarial input exceeded timeout — return whatever was collected so far.
            // An empty result means no dependencies are detected, which is safe (pessimistic: run proceeds).
        }

        return results;
    }

    /// <summary>
    /// Returns whether a match touches a masked region or ends next to one. Without this guard a
    /// code span can truncate a reference into a different valid id (e.g. <c>.../issues/4`0`</c>
    /// would be captured as issue 4) or inject the sentinel into a captured URL.
    /// </summary>
    private static bool IsTruncatedByMask(Match match, string maskedBody)
    {
        if (match.Value.Contains(MaskCharacter))
            return true;

        var afterMatch = match.Index + match.Length;
        return afterMatch < maskedBody.Length && maskedBody[afterMatch] == MaskCharacter;
    }

    /// <summary>
    /// Returns a copy of <paramref name="body"/> in which fenced code blocks, blockquote lines
    /// (including their lazy continuation lines) and inline code spans are replaced by
    /// <see cref="MaskCharacter"/>. Line breaks are preserved. Masking rather than deleting keeps
    /// a keyword and a reference from being joined across an ignored region.
    /// </summary>
    private static string MaskIgnoredRegions(string body)
    {
        var characters = body.ToCharArray();
        MaskFencedBlocks(characters);
        MaskBlockquotes(characters);
        MaskInlineCodeSpans(characters);
        return new string(characters);
    }

    /// <summary>Masks fenced code blocks opened by three or more backticks or tildes.</summary>
    private static void MaskFencedBlocks(char[] text)
    {
        var fenceChar = '\0';
        var fenceLength = 0;
        var position = 0;

        while (position < text.Length)
        {
            var end = LineEnd(text, position);

            if (fenceLength == 0)
            {
                if (TryOpenFenceOnLine(text, position, end, out var openedChar, out var openedLength))
                {
                    fenceChar = openedChar;
                    fenceLength = openedLength;
                    MaskLine(text, position, end);
                }
            }
            else
            {
                var closes = IsClosingFence(text, position, end, fenceChar, fenceLength);
                MaskLine(text, position, end);
                if (closes)
                    fenceLength = 0;
            }

            position = end + 1;
        }
    }

    /// <summary>
    /// Masks blockquote lines and the paragraph continuation lines that may omit the <c>&gt;</c>
    /// marker (CommonMark lazy continuation). The whole quoted paragraph is an example or quote,
    /// not a dependency declaration.
    /// </summary>
    private static void MaskBlockquotes(char[] text)
    {
        var inQuoteParagraph = false;
        var inQuoteFence = false;
        var quoteFenceChar = '\0';
        var quoteFenceLength = 0;
        var position = 0;

        while (position < text.Length)
        {
            var end = LineEnd(text, position);

            if (TryGetQuoteContent(text, position, end, out var contentStart))
            {
                var closesQuoteFence = inQuoteFence
                    && IsClosingFence(text, contentStart, end, quoteFenceChar, quoteFenceLength);
                var opensQuoteFence = !inQuoteFence
                    && TryOpenFence(text, contentStart, end, out quoteFenceChar, out quoteFenceLength);
                var isParagraph = !inQuoteFence
                    && !opensQuoteFence
                    && IsQuoteParagraph(text, contentStart, end);

                MaskLine(text, position, end);

                if (closesQuoteFence)
                    inQuoteFence = false;
                else if (opensQuoteFence)
                    inQuoteFence = true;

                inQuoteParagraph = isParagraph;
            }
            else if (inQuoteFence)
            {
                // An unclosed quoted fence ends with the quote; this line is outside it and real.
                inQuoteFence = false;
                inQuoteParagraph = false;
            }
            else if (inQuoteParagraph && !StartsBlock(text, position, end))
            {
                MaskLine(text, position, end);
            }
            else
            {
                inQuoteParagraph = false;
            }

            position = end + 1;
        }
    }

    /// <summary>
    /// Masks inline code spans. A span opens with a run of backticks and closes with a run of the
    /// same length. The search for the closer stops at a masked region, a blank line (a span cannot
    /// cross a paragraph break) and the end of the text. Escaped backticks are literal.
    /// </summary>
    private static void MaskInlineCodeSpans(char[] text)
    {
        var position = 0;
        var atLineStart = true;
        var inIndentedCode = false;
        var previousLineBlank = true;
        var listContentColumn = -1;

        while (position < text.Length)
        {
            if (atLineStart && TryConsumeLineStart(text, ref position, ref atLineStart, ref inIndentedCode, ref previousLineBlank, ref listContentColumn))
                continue;

            if (TryConsumeNonBacktickCharacter(text, ref position, ref atLineStart, ref previousLineBlank))
                continue;

            MaskBacktickSpan(text, ref position);
        }
    }

    /// <summary>
    /// Consumes the start-of-line state for the inline-code scan: blank lines, indented
    /// code blocks and lines already masked by fenced blocks or blockquotes. Returns <c>true</c> when
    /// the caller should skip the rest of the line.
    /// </summary>
    private static bool TryConsumeLineStart(
        char[] text,
        ref int position,
        ref bool atLineStart,
        ref bool inIndentedCode,
        ref bool previousLineBlank,
        ref int listContentColumn)
    {
        var lineEnd = LineEnd(text, position);

        if (IsBlank(text, position, lineEnd))
        {
            previousLineBlank = true;
            position = lineEnd + 1;
            return true;
        }

        var indent = LeadingSpaces(text, position, lineEnd);
        var contentStart = position + indent;
        var maskedBlockLine = contentStart < lineEnd && text[contentStart] == MaskCharacter;

        UpdateListContentColumn(text, indent, contentStart, lineEnd, maskedBlockLine, ref listContentColumn);

        var inListContent = listContentColumn >= 0 && indent >= listContentColumn;
        if (ShouldSkipIndentedCodeLine(text, position, maskedBlockLine, inListContent, inIndentedCode, previousLineBlank))
        {
            // A real indented code block stays unmasked (a documented residual). Skip only
            // its own lines: the same indentation inside a list item is ordinary content,
            // where inline code spans must still be masked.
            inIndentedCode = true;
            previousLineBlank = false;
            position = lineEnd + 1;
            return true;
        }

        inIndentedCode = false;
        previousLineBlank = false;
        atLineStart = false;

        if (maskedBlockLine)
        {
            position = lineEnd + 1;
            return true;
        }

        return false;
    }

    /// <summary>Updates the tracked list-item content column for the current line.</summary>
    private static void UpdateListContentColumn(
        char[] text,
        int indent,
        int contentStart,
        int lineEnd,
        bool maskedBlockLine,
        ref int listContentColumn)
    {
        if (maskedBlockLine)
            return;

        if (indent <= 3 && IsListMarker(text, contentStart, lineEnd))
            listContentColumn = ListContentColumn(text, contentStart, lineEnd);
        else if (listContentColumn < 0 || indent < listContentColumn)
            listContentColumn = -1;
    }

    /// <summary>Returns whether the line is an indented code line that must stay unmasked.</summary>
    private static bool ShouldSkipIndentedCodeLine(
        char[] text,
        int position,
        bool maskedBlockLine,
        bool inListContent,
        bool inIndentedCode,
        bool previousLineBlank)
    {
        return !maskedBlockLine
            && !inListContent
            && IsIndentedCodeLine(text, position)
            && (inIndentedCode || previousLineBlank);
    }

    /// <summary>
    /// Consumes a character that is not a backtick: line feeds, masked characters, backslash runs and
    /// ordinary characters. Returns <c>true</c> when the caller should advance to the next character.
    /// </summary>
    private static bool TryConsumeNonBacktickCharacter(
        char[] text,
        ref int position,
        ref bool atLineStart,
        ref bool previousLineBlank)
    {
        var character = text[position];

        if (character == '\n')
        {
            position++;
            atLineStart = true;
            previousLineBlank = false;
            return true;
        }

        if (character == MaskCharacter)
        {
            position++;
            return true;
        }

        if (character == '\\')
        {
            position += SkipBackslashRun(text, position);
            return true;
        }

        if (character != '`')
        {
            position++;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Masks the backtick code span starting at <paramref name="position"/> and advances past it.
    /// When no closer is found the cursor stays past the opening backtick run, as before.
    /// </summary>
    private static void MaskBacktickSpan(char[] text, ref int position)
    {
        var runStart = position;
        while (position < text.Length && text[position] == '`')
            position++;

        var runLength = position - runStart;
        var closerStart = FindCodeSpanCloser(text, position, runLength);
        if (closerStart < 0)
            return;

        MaskRange(text, runStart, closerStart + runLength);
        position = closerStart + runLength;
    }

    /// <summary>
    /// Finds the start of the next backtick run of exactly <paramref name="runLength"/> backticks.
    /// Returns -1 when a masked region, a blank line or the end of the text comes first. Backslashes
    /// are literal inside a code span, so they do not escape a closing backtick.
    /// </summary>
    private static int FindCodeSpanCloser(char[] text, int start, int runLength)
    {
        var position = start;

        while (position < text.Length)
        {
            var character = text[position];

            if (character == MaskCharacter)
                return -1;

            if (character == '\n' && IsBlankLineAt(text, position + 1))
                return -1;

            if (character != '`')
            {
                position++;
                continue;
            }

            var runStart = position;
            while (position < text.Length && text[position] == '`')
                position++;

            if (position - runStart == runLength)
                return runStart;
        }

        return -1;
    }

    /// <summary>
    /// Returns the characters to skip from a run of backslashes. An odd run followed by a backtick
    /// escapes that backtick (so both are skipped); an even run leaves the backtick as a delimiter.
    /// </summary>
    private static int SkipBackslashRun(char[] text, int start)
    {
        var position = start;
        while (position < text.Length && text[position] == '\\')
            position++;

        var length = position - start;
        return length % 2 == 1 && position < text.Length && text[position] == '`'
            ? length + 1
            : length;
    }

    /// <summary>Returns whether the line starting at <paramref name="start"/> is indented like code.</summary>
    private static bool IsIndentedCodeLine(char[] text, int start)
    {
        if (start < text.Length && text[start] == '\t')
            return true;

        var spaces = 0;
        while (start + spaces < text.Length && text[start + spaces] == ' ')
            spaces++;

        return spaces > 3;
    }

    /// <summary>Returns whether the line starting at <paramref name="start"/> is blank.</summary>
    private static bool IsBlankLineAt(char[] text, int start)
    {
        var position = start;
        while (position < text.Length && text[position] is ' ' or '\t' or '\r')
            position++;

        return position >= text.Length || text[position] == '\n';
    }

    /// <summary>Returns whether quote content is paragraph text that can continue lazily.</summary>
    private static bool IsQuoteParagraph(char[] text, int contentStart, int end)
        => !IsBlank(text, contentStart, end) && !StartsBlock(text, contentStart, end);

    /// <summary>
    /// Returns whether a line begins a block that ends a blockquote paragraph, so a following
    /// unmarked line is not a lazy continuation. Four-space indented lines cannot interrupt a
    /// paragraph and therefore do not count.
    /// </summary>
    private static bool StartsBlock(char[] text, int start, int end)
    {
        if (IsBlank(text, start, end))
            return true;

        var indent = LeadingSpaces(text, start, end);
        if (indent > 3)
            return false;

        var position = start + indent;
        if (position >= end)
            return true;

        if (text[position] is MaskCharacter or '>')
            return true;

        if (TryOpenFence(text, start, end, out _, out _))
            return true;

        return IsAtxHeading(text, position, end)
            || IsThematicBreak(text, position, end)
            || IsListMarker(text, position, end);
    }

    /// <summary>
    /// Returns whether the line starts a fence, either at its own content position or after a list
    /// marker on the same line (e.g. <c>- ```</c>).
    /// </summary>
    private static bool TryOpenFenceOnLine(char[] text, int start, int end, out char fenceChar, out int fenceLength)
    {
        if (TryOpenFence(text, start, end, out fenceChar, out fenceLength))
            return true;

        return TryGetListContentStart(text, start, end, out var contentStart)
            && TryOpenFence(text, contentStart, end, out fenceChar, out fenceLength);
    }

    /// <summary>Returns whether the content starts a fence: three or more backticks or tildes.</summary>
    private static bool TryOpenFence(char[] text, int start, int end, out char fenceChar, out int fenceLength)
    {
        fenceChar = '\0';
        fenceLength = 0;

        var indent = LeadingSpaces(text, start, end);
        var position = start + indent;
        if (position >= end || text[position] is not ('`' or '~'))
            return false;

        var fenceCharacter = text[position];
        var runStart = position;
        while (position < end && text[position] == fenceCharacter)
            position++;

        var length = position - runStart;
        if (length < 3)
            return false;

        // A backtick fence's info string cannot contain a backtick: such a line is a paragraph
        // with inline code, not a fence.
        if (fenceCharacter == '`')
        {
            for (var i = position; i < end; i++)
            {
                if (text[i] == '`')
                    return false;
            }
        }

        fenceChar = fenceCharacter;
        fenceLength = length;
        return true;
    }

    /// <summary>
    /// Returns whether the line closes a fence: the same fence character, a run at least as long
    /// as the opener, then only whitespace.
    /// </summary>
    private static bool IsClosingFence(char[] text, int start, int end, char fenceChar, int fenceLength)
    {
        var indent = LeadingSpaces(text, start, end);
        var position = start + indent;
        var runStart = position;
        while (position < end && text[position] == fenceChar)
            position++;

        if (position - runStart < fenceLength)
            return false;

        for (var i = position; i < end; i++)
        {
            if (text[i] is not (' ' or '\t' or '\r'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns the content start of a blockquote line (after up to three spaces and all
    /// <c>&gt;</c> markers), or <c>false</c> when the line is not a blockquote line. A quote inside
    /// a list item is found at any indentation.
    /// </summary>
    private static bool TryGetQuoteContent(char[] text, int start, int end, out int contentStart)
    {
        contentStart = start;
        var position = start;

        while (position < end && text[position] == ' ')
            position++;

        if (position >= end || text[position] != '>')
            return false;

        while (position < end && text[position] == '>')
        {
            position++;
            if (position < end && text[position] == ' ')
                position++;
        }

        contentStart = position;
        return true;
    }

    /// <summary>Returns whether the content is an ATX heading (<c>#</c> to <c>######</c> followed by a space).</summary>
    private static bool IsAtxHeading(char[] text, int start, int end)
    {
        var position = start;
        var hashes = 0;

        while (position < end && text[position] == '#')
        {
            hashes++;
            position++;
        }

        return hashes is >= 1 and <= 6
            && (position >= end || text[position] is ' ' or '\t' or '\r');
    }

    /// <summary>Returns whether the content is a thematic break (<c>***</c>, <c>---</c> or <c>___</c>).</summary>
    private static bool IsThematicBreak(char[] text, int start, int end)
    {
        char? marker = null;
        var count = 0;

        for (var i = start; i < end; i++)
        {
            var character = text[i];
            if (character is ' ' or '\t' or '\r')
                continue;

            if (character is not ('*' or '-' or '_'))
                return false;

            if (marker is null)
                marker = character;
            else if (marker != character)
                return false;

            count++;
        }

        return count >= 3;
    }

    /// <summary>Returns whether the content starts a bullet or ordered list item.</summary>
    private static bool IsListMarker(char[] text, int start, int end)
    {
        var character = text[start];
        if (character is '-' or '*' or '+')
            return start + 1 >= end || text[start + 1] is ' ' or '\t' or '\r';

        var position = start;
        var digits = 0;
        while (position < end && char.IsAsciiDigit(text[position]) && digits < 9)
        {
            digits++;
            position++;
        }

        if (digits == 0 || position >= end || text[position] is not ('.' or ')'))
            return false;

        position++;
        return position >= end || text[position] is ' ' or '\t' or '\r';
    }

    /// <summary>
    /// Returns the column at which a list item's content starts. The marker must already be
    /// validated with <see cref="IsListMarker"/>.
    /// </summary>
    private static int ListContentColumn(char[] text, int start, int end)
    {
        var position = start;
        if (text[position] is '-' or '*' or '+')
        {
            position++;
        }
        else
        {
            while (position < end && char.IsAsciiDigit(text[position]))
                position++;
            position++;
        }

        var afterMarker = position;
        var spaces = 0;
        while (position < end && text[position] == ' ' && spaces < 5)
        {
            spaces++;
            position++;
        }

        return spaces is >= 1 and <= 4 ? afterMarker + spaces : afterMarker + 1;
    }

    /// <summary>
    /// Returns where a list item's content starts on this line when the line begins with a list
    /// marker, so a fence can open on the marker line (e.g. <c>- ```</c>). The caller still
    /// validates that a fence or other block starts there.
    /// </summary>
    private static bool TryGetListContentStart(char[] text, int start, int end, out int contentStart)
    {
        contentStart = start;
        var indent = LeadingSpaces(text, start, end);
        if (indent > 3)
            return false;

        var position = start + indent;
        if (position >= end || !IsListMarker(text, position, end))
            return false;

        contentStart = ListContentColumn(text, position, end);
        return contentStart < end;
    }

    /// <summary>Returns the index of the next line feed, or the text length when none is left.</summary>
    private static int LineEnd(char[] text, int start)
    {
        var newline = Array.IndexOf(text, '\n', start);
        return newline < 0 ? text.Length : newline;
    }

    /// <summary>Returns whether the line range contains only spaces, tabs or a carriage return.</summary>
    private static bool IsBlank(char[] text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (text[i] is not (' ' or '\t' or '\r'))
                return false;
        }

        return true;
    }

    /// <summary>Returns the number of leading spaces on the line, capped at its length.</summary>
    private static int LeadingSpaces(char[] text, int start, int end)
    {
        var position = start;
        while (position < end && text[position] == ' ')
            position++;

        return position - start;
    }

    /// <summary>Masks every character in the range except line feeds.</summary>
    private static void MaskRange(char[] text, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (text[i] != '\n')
                text[i] = MaskCharacter;
        }
    }

    /// <summary>Masks a single line, preserving its terminating line feed.</summary>
    private static void MaskLine(char[] text, int start, int end) => MaskRange(text, start, end);

    /// <summary>
    /// Adds the dependency reference captured by <paramref name="match"/> to <paramref name="results"/>,
    /// skipping duplicates and self-references.
    /// </summary>
    private static void AddMatch(
        Match match,
        int? selfIdentifier,
        HashSet<int> seenNumbers,
        HashSet<string> seenUrls,
        List<DependencyRef> results)
    {
        if (match.Groups[1].Success)
        {
            // GitHub issue URL
            AddUrl(match.Groups[1].Value, seenUrls, results);
        }
        else if (match.Groups[2].Success)
        {
            // GitLab issue URL
            AddUrl(match.Groups[2].Value, seenUrls, results);
        }
        else if (match.Groups[3].Success)
        {
            // #digits
            AddNumber(match.Groups[3].Value, selfIdentifier, seenNumbers, results);
        }
        // Group 4 (alpha identifier like PROJ-123) is never a numeric dependency — skip.
    }

    private static void AddUrl(string url, HashSet<string> seenUrls, List<DependencyRef> results)
    {
        if (seenUrls.Add(url))
            results.Add(new UrlRef(url));
    }

    private static void AddNumber(string value, int? selfIdentifier, HashSet<int> seenNumbers, List<DependencyRef> results)
    {
        if (!int.TryParse(value, out var issueNumber) || issueNumber <= 0)
            return;
        if (selfIdentifier.HasValue && issueNumber == selfIdentifier.Value)
            return;
        if (seenNumbers.Add(issueNumber))
            results.Add(new NumberRef(issueNumber));
    }
}
