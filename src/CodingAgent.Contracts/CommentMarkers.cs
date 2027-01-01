namespace CodingAgent.Pipeline;

/// <summary>
/// HTML comment markers and headers used to identify pipeline-generated comments on issues.
/// These markers are used for both emission (writing comments) and detection (finding existing comments).
/// </summary>
public static class CommentMarkers
{
    /// <summary>Header for the agent analysis comment posted on issues.</summary>
    public const string AnalysisHeader = "## 🤖 Agent Analysis";

    /// <summary>HTML marker indicating a gate rejection comment (issue needs refinement).</summary>
    public const string GateRejection = "<!-- agent:gate-rejection -->";

    /// <summary>HTML marker indicating a gate won't-do comment (agent declined the issue).</summary>
    public const string GateWontDo = "<!-- agent:gate-wont-do -->";

    /// <summary>HTML marker indicating an issue feedback comment.</summary>
    public const string IssueFeedback = "<!-- agent:issue-feedback -->";

    /// <summary>Emoji prefix shared by all pipeline-generated comment headers.</summary>
    public const string PipelinePrefix = "## 🤖";

    /// <summary>HTML comment prefix used to tag agent-generated comments for detection.</summary>
    public const string AgentCommentPrefix = "<!-- agent:";

    /// <summary>HTML marker for the decomposition plan comment.</summary>
    public const string DecompositionPlan = "<!-- agent:decomposition-plan -->";

    /// <summary>HTML marker for the decomposition summary comment.</summary>
    public const string DecompositionSummary = "<!-- agent:decomposition-summary -->";

    /// <summary>HTML marker for the comment of an epic review. With missing sub-issues it carries <see cref="DecompositionPlan"/> too.</summary>
    public const string EpicReview = "<!-- agent:epic-review -->";

    /// <summary>HTML marker for the PR review comment.</summary>
    public const string PrReview = "<!-- agent:pr-review -->";

    /// <summary>HTML marker for the comment a PR rework run posts on the pull request.</summary>
    public const string PrRework = "<!-- agent:pr-rework -->";

    /// <summary>
    /// Determines whether a comment body is pipeline-generated (should be filtered from listings).
    /// Checks for <see cref="PipelinePrefix"/> or <see cref="AgentCommentPrefix"/>.
    /// </summary>
    public static bool IsPipelineGeneratedComment(string? body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        return body.StartsWith(PipelinePrefix, StringComparison.Ordinal)
            || body.Contains(AgentCommentPrefix);
    }
}
