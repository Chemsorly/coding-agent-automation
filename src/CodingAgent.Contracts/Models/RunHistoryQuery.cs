namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Paging and filter options for a run-history read. Shared by <c>IPipelineRunHistoryService</c>,
/// <c>IPipelineApiRunHistoryClient</c> and the <c>GET /api/pipeline-runs</c> endpoint, which binds it from
/// the query string via <c>[AsParameters]</c> — the property names are the query-string keys
/// (matched case-insensitively) and the constructor defaults apply when a key is absent.
/// </summary>
/// <param name="Page">1-based page number.</param>
/// <param name="PageSize">Number of items per page.</param>
/// <param name="FeedbackOnly">When true, returns only runs with non-null Feedback. Applied DB-side, before paging.</param>
/// <param name="IncludeActive">
/// When true, the API endpoint merges in-flight runs that have not reached history yet. Only the endpoint
/// honours it; <c>IPipelineRunHistoryService</c> implementations read persisted history and ignore it.
/// </param>
/// <param name="FinalStep">Optional outcome filter (e.g. <see cref="PipelineStep.Failed"/>); null returns all outcomes. Applied DB-side so pagination stays correct.</param>
/// <param name="ProjectId">Optional project scope; null returns all projects. Applied DB-side.</param>
/// <param name="Since">Optional start-date filter; when set, only runs with StartedAt &gt;= this value are returned. Applied DB-side. Null means no date filter ("All" window).</param>
/// <param name="RunType">Optional run type filter (e.g. <see cref="PipelineRunType.Consolidation"/>); null returns all types. Applied DB-side so pagination stays correct.</param>
/// <param name="Outcomes">Optional outcome filter: only runs whose stored outcome is one of these values. Runs without a stored outcome never match. Applied DB-side so pagination stays correct.</param>
/// <param name="RunTypes">Optional run type filter with several values (Decomposition has two types); null or empty returns all types. Applied DB-side so pagination stays correct.</param>
public sealed record RunHistoryQuery(
    int Page = 1,
    int PageSize = 50,
    bool FeedbackOnly = false,
    bool IncludeActive = false,
    PipelineStep? FinalStep = null,
    string? ProjectId = null,
    DateTimeOffset? Since = null,
    PipelineRunType? RunType = null,
    RunOutcome[]? Outcomes = null,
    PipelineRunType[]? RunTypes = null)
{
    /// <summary>The largest page the run-history store serves; the endpoints refuse a larger one with 400.</summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    /// Optional issue or pull request number: only runs for that issue or pull request, and runs that opened it. Applied
    /// DB-side so pagination stays correct. Set in code only (the MCP server's <c>find_runs</c>); the endpoints bind the
    /// constructor parameters and never this.
    /// </summary>
    public string? Number { get; init; }

    /// <summary>
    /// Whether a run on <paramref name="issueIdentifier"/> with <paramref name="pullRequestUrl"/> matches
    /// <see cref="Number"/>. Both GitHub (<c>/pull/12</c>) and GitLab (<c>/-/merge_requests/12</c>) end the URL with it.
    /// </summary>
    public bool MatchesNumber(string issueIdentifier, string? pullRequestUrl) =>
        string.IsNullOrEmpty(Number)
        || issueIdentifier == Number
        || pullRequestUrl?.EndsWith("/" + Number, StringComparison.Ordinal) == true;
}
