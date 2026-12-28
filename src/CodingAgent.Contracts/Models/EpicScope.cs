using MessagePack;

namespace CodingAgent.Pipeline.Models;

/// <summary>An epic and its parts, as the tracker shows them.</summary>
[MessagePackObject]
public sealed record EpicScope
{
    /// <summary>The epic's identifier in its own tracker.</summary>
    [Key(0)]
    public required string Identifier { get; init; }

    [Key(1)]
    public required string Title { get; init; }

    [Key(2)]
    public string? Url { get; init; }

    /// <summary>Whether the epic's author is known to be on the repository. False can still be a member.</summary>
    [Key(3)]
    public bool IsAuthorVerified { get; init; }

    [Key(4)]
    public required IReadOnlyList<EpicPart> Parts { get; init; }
}

/// <summary>One issue an epic was split into. It may live in another tracker than the epic.</summary>
[MessagePackObject]
public sealed record EpicPart
{
    /// <summary>The issue's identifier in its own tracker: unique only together with <see cref="Url"/>.</summary>
    [Key(0)]
    public required string Identifier { get; init; }

    [Key(1)]
    public required string Title { get; init; }

    [Key(2)]
    public string? Url { get; init; }

    [Key(3)]
    public bool IsClosed { get; init; }

    /// <summary>Why it was closed, in the provider's words (GitHub: <c>completed</c>, <c>not_planned</c>, <c>duplicate</c>). Null when open or not told (GitLab).</summary>
    [Key(4)]
    public string? CloseReason { get; init; }

    /// <summary>Whether the author is known to be on the repository. False can still be a member.</summary>
    [Key(5)]
    public bool IsAuthorVerified { get; init; }

    [Key(6)]
    public string Description { get; init; } = "";
}
