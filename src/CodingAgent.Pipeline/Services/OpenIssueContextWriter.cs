using System.Text;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Downloads open issues and writes them as markdown files to the workspace
/// for agent deduplication context. Reusable across pipeline phases.
/// Accepts <see cref="IAgentIssueOperations"/> (proxied through orchestrator) rather than
/// IIssueProvider directly, keeping the agent credential-free.
/// </summary>
/// <remarks>
/// This is the authoritative implementation used by both <c>WriteOpenIssueContextStep</c>
/// (production pipeline) and <c>BrainSyncService</c>.
/// </remarks>
public sealed class OpenIssueContextWriter : IOpenIssueContextWriter
{
    private readonly ILogger _logger;

    /// <summary>
    /// Number of days to look back when fetching closed sibling issues.
    /// </summary>
    internal const int ClosedIssueLookbackDays = 30;

    /// <summary>
    /// How many of <paramref name="maxIssues"/> are for closed issues: a quarter, capped so that at least one
    /// open issue remains.
    /// </summary>
    internal static int ClosedIssueBudget(int maxIssues) => Math.Min(Math.Max(1, maxIssues / 4), maxIssues - 1);

    public OpenIssueContextWriter(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<int> WriteOpenIssueContextAsync(
        IAgentIssueOperations issueOps,
        WorkspacePath workspacePath,
        int maxIssues,
        CancellationToken ct)
    {
        return WriteOpenIssueContextAsync(issueOps, workspacePath, maxIssues, includeClosedSiblings: false, ct);
    }

    /// <inheritdoc />
    public async Task<int> WriteOpenIssueContextAsync(
        IAgentIssueOperations issueOps,
        WorkspacePath workspacePath,
        int maxIssues,
        bool includeClosedSiblings,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issueOps);
        ArgumentException.ThrowIfNullOrEmpty(workspacePath.Value, nameof(workspacePath)); // NOSONAR S3236 — names the parameter, not the .Value expression

        if (maxIssues < 1)
        {
            _logger.Warning("MaxIssues must be at least 1, received {MaxIssues}. Using 1.", maxIssues);
            maxIssues = 1;
        }

        var outputDir = Path.Combine(workspacePath, AgentWorkspacePaths.OpenIssuesDirectory);
        Directory.CreateDirectory(outputDir);

        // Budget allocation: when including closed siblings, reserve a portion for closed issues
        int openBudget;
        int closedBudget;

        if (includeClosedSiblings)
        {
            closedBudget = ClosedIssueBudget(maxIssues);
            openBudget = maxIssues - closedBudget;
        }
        else
        {
            openBudget = maxIssues;
            closedBudget = 0;
        }

        // Paginate through open issues to collect identifiers up to the budget
        var openIdentifiers = await CollectIssueIdentifiersAsync(issueOps, openBudget, ct);

        // Collect closed issue identifiers if requested
        var closedIdentifiers = new List<string>();
        if (includeClosedSiblings && closedBudget > 0)
        {
            closedIdentifiers = await CollectClosedIssueIdentifiersAsync(issueOps, closedBudget, ct);
            // Remove any closed identifiers that overlap with open (shouldn't happen but be safe)
            var openSet = new HashSet<string>(openIdentifiers);
            closedIdentifiers.RemoveAll(id => openSet.Contains(id));
            // TODO: After deduplication, freed slots are not reclaimed for additional issues.
            // Consider fetching more open issues to fill the remaining budget when duplicates are removed.
        }

        if (openIdentifiers.Count == 0 && closedIdentifiers.Count == 0)
        {
            _logger.Information("No issues found to write as context");
            return 0;
        }

        // Fetch each issue's detail and write to workspace
        var writtenCount = 0;
        writtenCount += await WriteIssueFilesAsync(issueOps, openIdentifiers, outputDir, isClosed: false, ct);
        writtenCount += await WriteIssueFilesAsync(issueOps, closedIdentifiers, outputDir, isClosed: true, ct);

        var totalIdentifiers = openIdentifiers.Count + closedIdentifiers.Count;
        if (writtenCount == 0 && totalIdentifiers > 0)
        {
            _logger.Warning(
                "WriteOpenIssueContext wrote 0 files despite {TotalIdentifiers} identifiers collected " +
                "(open={OpenCount}, closed={ClosedCount}) — all RequestGetIssue calls may have failed",
                totalIdentifiers, openIdentifiers.Count, closedIdentifiers.Count);
        }
        else
        {
            _logger.Information("Wrote {WrittenCount} issue context files (open={OpenCount}, closed={ClosedCount})",
                writtenCount, openIdentifiers.Count, closedIdentifiers.Count);
        }

        return writtenCount;
    }

    private async Task<int> WriteIssueFilesAsync(
        IAgentIssueOperations issueOps,
        List<string> identifiers,
        string outputDir,
        bool isClosed,
        CancellationToken ct)
    {
        var writtenCount = 0;

        var resolvedOutputDir = Path.GetFullPath(outputDir);

        foreach (var identifier in identifiers)
        {
            ct.ThrowIfCancellationRequested();

            // Containment check: validate BEFORE the try-catch so a traversal attempt propagates to
            // the caller rather than being swallowed by the per-item exception handler below.
            // An identifier sourced from an external provider could contain directory-separator
            // sequences (e.g. "../../etc/passwd") that cause Path.Combine to resolve outside outputDir.
            var candidatePath = Path.Combine(outputDir, $"{identifier}.md");
            var resolvedCandidate = Path.GetFullPath(candidatePath);
            if (!resolvedCandidate.StartsWith(resolvedOutputDir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                // Sanitize the identifier before embedding it in the message to prevent log injection
                // via embedded newline sequences (e.g. "../../x\n[ERROR] fake log entry").
                var safeIdentifier = identifier.ReplaceLineEndings("\\n");
                throw new InvalidOperationException(
                    $"Issue identifier '{safeIdentifier}' resolves to '{resolvedCandidate}' " +
                    $"which is outside the permitted output directory '{resolvedOutputDir}'.");
            }

            try
            {
                var detail = await issueOps.GetIssueAsync(identifier, ct);
                var content = FormatIssueMarkdown(detail, isClosed);

                await File.WriteAllTextAsync(candidatePath, content, Encoding.UTF8, ct);
                writtenCount++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex,
                    "Failed to fetch or write {State} issue {Identifier}: {Error}",
                    isClosed ? "closed" : "open", identifier, ex.Message);
            }
        }

        return writtenCount;
    }

    private async Task<List<string>> CollectIssueIdentifiersAsync(
        IAgentIssueOperations issueOps, int maxIssues, CancellationToken ct)
    {
        var identifiers = new List<string>();
        var page = 1;
        const int pageSize = 30;

        try
        {
            while (identifiers.Count < maxIssues)
            {
                ct.ThrowIfCancellationRequested();

                var result = await issueOps.ListOpenIssuesAsync(page, pageSize, labels: null, ct);

                foreach (var issue in result.Items)
                {
                    if (identifiers.Count >= maxIssues)
                        break;

                    identifiers.Add(issue.Identifier);
                }

                if (!result.HasMore || result.Items.Count == 0)
                    break;

                page++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Failed to list open issues at page {Page}: {Error}. Proceeding with {Count} identifiers collected so far.",
                page, ex.Message, identifiers.Count);
        }

        return identifiers;
    }

    private async Task<List<string>> CollectClosedIssueIdentifiersAsync(
        IAgentIssueOperations issueOps, int maxIssues, CancellationToken ct)
    {
        var identifiers = new List<string>();
        var page = 1;
        const int pageSize = 30;
        var since = DateTime.UtcNow.AddDays(-ClosedIssueLookbackDays);

        try
        {
            while (identifiers.Count < maxIssues)
            {
                ct.ThrowIfCancellationRequested();

                var result = await issueOps.ListClosedIssuesAsync(page, pageSize, labels: null, since, ct);

                foreach (var issue in result.Items)
                {
                    if (identifiers.Count >= maxIssues)
                        break;

                    identifiers.Add(issue.Identifier);
                }

                if (!result.HasMore || result.Items.Count == 0)
                    break;

                page++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "Failed to list closed issues at page {Page}: {Error}. Proceeding with {Count} identifiers collected so far.",
                page, ex.Message, identifiers.Count);
        }

        return identifiers;
    }

    /// <summary>
    /// Formats an issue detail as a markdown file with YAML front-matter.
    /// When <paramref name="isClosed"/> is true, includes a <c>status: closed</c> field
    /// to distinguish closed issues from open ones.
    /// </summary>
    internal static string FormatIssueMarkdown(IssueDetail detail, bool isClosed = false)
    {
        var sb = new StringBuilder();

        // YAML front-matter
        sb.AppendLine("---");
        sb.Append("identifier: \"").Append(EscapeYamlString(detail.Identifier)).AppendLine("\"");
        sb.Append("title: \"").Append(EscapeYamlString(UnverifiedInputText.Title(detail))).AppendLine("\"");
        if (isClosed)
        {
            sb.AppendLine("status: closed");
        }
        sb.Append("labels: [");
        for (var i = 0; i < detail.Labels.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('"').Append(EscapeYamlString(detail.Labels[i])).Append('"');
        }
        sb.AppendLine("]");
        sb.AppendLine("---");
        sb.AppendLine();
        // NOTE [WARNING]: detail.Description is written verbatim with no size cap. A very large description
        // (e.g. hundreds of MB from an attacker-controlled or misconfigured issue tracker) will be written
        // entirely to disk, potentially exhausting available space on the agent host. Consider applying a
        // maximum length (e.g. truncate at 1 MB) before appending.
        if (detail.IsAuthorVerified)
        {
            sb.Append(detail.Description);
        }
        else
        {
            UnverifiedInputText.AppendSectionStart(sb);
            sb.Append(AgentTextNormalizer.Normalize(detail.Description));
        }

        return sb.ToString();
    }

    private static string EscapeYamlString(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");
    }
}
