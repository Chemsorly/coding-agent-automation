namespace CodingAgent.Pipeline.Models;

public sealed class IssueSummary : IHasCreatedAt
{
    public required string Identifier { get; init; }  // e.g., "123"
    public required string Title { get; init; }
    public required IReadOnlyList<string> Labels { get; init; }

    /// <summary>
    /// Hex colour values (without leading '#') for each label, keyed by label name.
    /// Only populated by providers that expose colour data (e.g. GitHub). Null for providers that don't.
    /// </summary>
    public IReadOnlyDictionary<string, string>? LabelColors { get; init; }

    /// <summary>Issue creation date, used for FIFO ordering in the pipeline loop.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>Issue body text, used for dependency reference parsing. Null when not populated.</summary>
    public string? Description { get; init; }

    /// <summary>Web URL of the issue on the provider (GitHub HtmlUrl / GitLab WebUrl), or null if unknown.</summary>
    public string? Url { get; init; }

    /// <summary>When the issue was closed. Null for an open issue, or when the provider did not say.</summary>
    public DateTime? ClosedAt { get; init; }

    /// <summary>Why the issue was closed, in the provider's words (GitHub: <c>completed</c>, <c>not_planned</c>, <c>duplicate</c>). Null for an open issue, or when the provider gives none (GitLab).</summary>
    public string? CloseReason { get; init; }

    /// <summary>Whether the author is on the repository, by the same rule as <see cref="IssueComment.IsVerified"/>. Absent on the wire it reads false.</summary>
    public bool IsAuthorVerified { get; init; }
}
