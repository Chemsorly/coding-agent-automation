using System.Text.RegularExpressions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>The one comment a PR rework run posts on its pull request.</summary>
public static partial class PullRequestReworkComment
{
    private const string Heading = "## 🤖 PR Rework";
    private const string NoSummaryText = "The agent wrote no summary.";
    private const string FooterSuffix = "Automated rework via pipeline";
    private const int MaxSummaryLength = 20_000;

    /// <summary>The comment of a run whose agent worked: its summary, how it ended and the quality gates.</summary>
    public static string Build(PipelineRun run, string? summary, string status)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(status);

        var text = NoSummaryText;
        if (!string.IsNullOrWhiteSpace(summary))
        {
            var safe = Neutralize(summary);
            text = safe[..Math.Min(safe.Length, MaxSummaryLength)];
        }

        List<string> parts = [text, status];
        if (run.LatestQualityReport is { } report)
            parts.Add(PipelineFormatting.FormatQualityGateSummary(report));

        return Compose(run, parts);
    }

    /// <summary>The comment of a run that ends before the agent works, saying why.</summary>
    public static string ForRefusal(PipelineRun run, string reason)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(reason);

        return Compose(run, [reason]);
    }

    /// <summary>
    /// Posts <paramref name="body"/> on the run's pull request. A failure is only logged, so it never changes how
    /// the run ends; the run's own cancellation propagates.
    /// </summary>
    internal static async Task TryPostAsync(
        IRepositoryProvider repoProvider, PipelineRun run, string body, Serilog.ILogger logger, CancellationToken ct)
    {
        var number = run.LinkedPullRequest!.Number;
        try
        {
            await repoProvider.SubmitPullRequestReviewAsync(number, body, PullRequestReviewType.Comment, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.Warning(ex, "Pipeline {RunId} could not post the rework comment on PR #{PrNumber}", run.RunId, number);
        }
    }

    /// <summary>
    /// The agent reads untrusted text, so what it wrote, or what an error of its call quotes, must not mention
    /// anybody, hide the lines below it in a comment, or run a GitLab quick action (a line that starts with
    /// <c>/</c>) with the pipeline's token.
    /// </summary>
    internal static string Neutralize(string text) =>
        QuickActionStart().Replace(TextSanitizer.SanitizeMarkdown(text), "$1\u200B/");

    [GeneratedRegex(@"((?:^|[\r\n])[^\S\r\n]*)/", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex QuickActionStart();

    private static string Compose(PipelineRun run, IEnumerable<string> content) =>
        string.Join("\n\n",
        [
            CommentMarkers.PrRework,
            Heading,
            .. content,
            AgentPostFooter.Format(run, AgentPostFooter.CostSoFarLabel, FooterSuffix)
        ]);
}
