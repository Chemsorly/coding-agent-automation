using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Extracts linked issue context for PR review runs.
/// Phase 1: Writes pre-fetched linked issue details as files to the workspace (.agent/ directory).
/// Phase 2: Synthesizes IssueDetail and ParsedIssue on the context so ReviewCodeStep works unchanged.
/// Phase 3: Fetches and writes PR conversation context for review agents.
/// </summary>
public sealed class ExtractLinkedIssuesStep : IPipelineStep
{
    public string StepName => "ExtractLinkedIssues";

    private readonly IssueDescriptionParser _issueParser;

    public ExtractLinkedIssuesStep(IssueDescriptionParser issueParser)
    {
        ArgumentNullException.ThrowIfNull(issueParser);
        _issueParser = issueParser;
    }

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("ExtractLinkedIssues");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());

        context.Callbacks.TransitionTo(PipelineStep.ExtractingLinkedIssues);

        if (!int.TryParse(context.Run.IssueIdentifier, out var prNumber))
        {
            context.Logger.Warning("PR identifier '{Identifier}' is not a valid integer, skipping linked issue extraction",
                context.Run.IssueIdentifier);
            return StepResult.Continue;
        }

        var prTitle = context.Run.IssueTitle ?? $"PR #{prNumber}";
        var prDescription = context.Run.ReviewPrDescription ?? "";

        var linkedIssues = context.Run.LinkedIssueContexts ?? Array.Empty<LinkedIssueContext>();

        // --- Phase 1: Write pre-fetched linked issues to workspace ---
        await WriteLinkedIssueFilesAsync(context, linkedIssues, prNumber, ct);

        // --- Phase 2: Synthesize IssueDetail/ParsedIssue for ReviewCodeStep ---
        SynthesizePrContext(context, linkedIssues, prNumber, prTitle, prDescription);

        activity?.SetTag(UnverifiedInputTelemetry.AuthorVerifiedTag, context.Issue!.IsAuthorVerified);

        // --- Phase 3: Write PR conversation context (non-fatal) ---
        _ = await PrConversationContextWriter.WriteAsync(context, prNumber, ct);

        return StepResult.Continue;
    }

    /// <summary>
    /// Phase 1: writes pre-fetched linked issue details as files to the workspace (.agent/ directory).
    /// Linked issues were fetched at dispatch time and included in the job assignment.
    /// </summary>
    private static async Task WriteLinkedIssueFilesAsync(
        PipelineStepContext context,
        IReadOnlyList<LinkedIssueContext> linkedIssues,
        int prNumber,
        CancellationToken ct)
    {
        if (linkedIssues.Count == 0) return;

        var issueContextDir = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.MetadataDirectory);
        Directory.CreateDirectory(issueContextDir);

        foreach (var issue in linkedIssues)
        {
            // Sanitize identifier to prevent path traversal
            var safeId = Path.GetFileName(issue.Identifier);
            if (string.IsNullOrWhiteSpace(safeId) || safeId != issue.Identifier)
            {
                context.Logger.Warning("Skipping linked issue with unsafe identifier: {Identifier}", issue.Identifier);
                continue;
            }

            const int MaxDescriptionLength = 32_768; // 32KB cap
            var text = issue.IsAuthorVerified ? issue.Description : AgentTextNormalizer.Normalize(issue.Description);
            var description = text.Length > MaxDescriptionLength
                ? text[..MaxDescriptionLength] + "\n\n[... truncated ...]"
                : text;
            var filePath = Path.Combine(issueContextDir, $"linked-issue-{safeId}.md");
            var content = issue.IsAuthorVerified
                ? $"# Issue #{issue.Identifier}: {issue.Title}\n\n{description}"
                : $"# Issue #{issue.Identifier}: {AgentTextNormalizer.Normalize(issue.Title)}\n\n{UnverifiedInputText.SectionHeading}\n\n{UnverifiedInputText.SectionRule}\n\n{description}";
            await File.WriteAllTextAsync(filePath, content, ct);
        }

        context.Logger.Information("Wrote {Count} linked issue file(s) to workspace for PR #{PrNumber}",
            linkedIssues.Count, prNumber);
    }

    /// <summary>
    /// Phase 2: synthesizes IssueDetail and ParsedIssue on the context from pre-fetched linked issues
    /// or PR metadata fallback, so ReviewCodeStep works unchanged.
    /// </summary>
    private void SynthesizePrContext(
        PipelineStepContext context,
        IReadOnlyList<LinkedIssueContext> linkedIssues,
        int prNumber,
        string prTitle,
        string prDescription)
    {
        if (linkedIssues.Count > 0)
        {
            // Use the first linked issue as the primary context (agent sees all via files)
            var primary = linkedIssues[0];
            context.Issue = new IssueDetail
            {
                Identifier = primary.Identifier,
                Title = primary.Title,
                Description = primary.Description,
                Labels = Array.Empty<string>(),
                IsAuthorVerified = primary.IsAuthorVerified
            };
            context.ParsedIssue = _issueParser.Parse(
                primary.IsAuthorVerified ? primary.Description : AgentTextNormalizer.Normalize(primary.Description));
        }
        else
        {
            // No linked issue found — synthesize from PR metadata
            context.Logger.Warning("No linked issue context for PR #{PrNumber}, synthesizing from PR metadata", prNumber);
            context.Issue = new IssueDetail
            {
                Identifier = prNumber.ToString(),
                Title = prTitle,
                Description = prDescription,
                Labels = Array.Empty<string>(),
                IsAuthorVerified = context.Run.ReviewPrAuthorVerified
            };
            context.ParsedIssue = _issueParser.Parse(
                context.Run.ReviewPrAuthorVerified ? prDescription : AgentTextNormalizer.Normalize(prDescription));
        }
    }
}
