using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Helpers;

/// <summary>Runs on one part of an epic, for the tests of the "Scope boundary" section.</summary>
internal static class EpicScopeTestData
{
    public const string Heading = "## Scope boundary";

    /// <summary>The URL of the run's own issue.</summary>
    public const string OwnIssueUrl = "https://github.com/org/repo/issues/42";

    public static string IssueUrl(int number) => $"https://github.com/org/repo/issues/{number}";

    public static EpicPart Part(
        int number,
        string title,
        bool closed = false,
        string? closeReason = null,
        string? url = null,
        bool verified = true) => new()
        {
            Identifier = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Title = title,
            Url = url ?? IssueUrl(number),
            IsClosed = closed,
            CloseReason = closeReason,
            IsAuthorVerified = verified
        };

    /// <summary>Epic #1 of the same tracker with <paramref name="parts"/>.</summary>
    public static EpicScope Epic(params EpicPart[] parts) => new()
    {
        Identifier = "1",
        Title = "Rebuild the checkout",
        Url = IssueUrl(1),
        IsAuthorVerified = true,
        Parts = parts
    };

    /// <summary>Makes <paramref name="run"/> the run on part #42 of epic #1, with one other open part.</summary>
    public static void MakePartOfAnEpic(PipelineRun run)
    {
        run.IssueUrl = OwnIssueUrl;
        run.EpicScope = Epic(Part(42, "The service"), Part(43, "The page"));
    }
}
