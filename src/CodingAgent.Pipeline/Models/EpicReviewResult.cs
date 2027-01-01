namespace CodingAgent.Pipeline.Models;

/// <summary>What an epic review found, as its agent wrote it to <see cref="AgentWorkspacePaths.EpicReviewResultFilePath"/>.</summary>
public sealed record EpicReviewResult
{
    public string Summary { get; init; } = "";

    /// <summary>Every goal the epic states.</summary>
    public IReadOnlyList<EpicReviewGoal> Goals { get; init; } = [];

    /// <summary>The sub-issues that would close the gaps, the most important first.</summary>
    public IReadOnlyList<EpicReviewPart> MissingParts { get; init; } = [];

    /// <summary>The outcome follows from the goals, never from a verdict of the agent.</summary>
    public EpicReviewOutcome Outcome
    {
        get
        {
            if (Goals.Count == 0)
                return EpicReviewOutcome.NeedsPerson;
            if (Goals.All(g => g.State == EpicReviewGoalState.Met))
                return EpicReviewOutcome.GoalsMet;
            return MissingParts.Count > 0 ? EpicReviewOutcome.PartsProposed : EpicReviewOutcome.NeedsPerson;
        }
    }
}

/// <summary>What happens to the epic after its review.</summary>
public enum EpicReviewOutcome
{
    /// <summary>The code meets every goal: a person can close the epic.</summary>
    GoalsMet,

    /// <summary>Goals are not met, and the review proposes the sub-issues that are missing: a person approves them.</summary>
    PartsProposed,

    /// <summary>The epic states no goal, or a gap has no proposal: a person decides.</summary>
    NeedsPerson
}

public enum EpicReviewGoalState
{
    Met,
    Partly,
    Missing
}

/// <summary>One goal of the epic and whether the code meets it.</summary>
public sealed record EpicReviewGoal(string Goal, EpicReviewGoalState State, string Explanation, string Evidence);

/// <summary>One missing sub-issue. The fields are the columns of a decomposition plan, which phase 2 reads.</summary>
public sealed record EpicReviewPart(string Title, string Scope, string Dependencies, string Verification, string Repository);
