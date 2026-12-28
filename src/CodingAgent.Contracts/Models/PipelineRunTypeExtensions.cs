namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Extension methods for <see cref="PipelineRunType"/>.
/// </summary>
public static class PipelineRunTypeExtensions
{
    /// <summary>True when the run's subject is a pull request: a review or a rework of one.</summary>
    public static bool IsPullRequestRun(this PipelineRunType runType) => runType is PipelineRunType.Review or PipelineRunType.Rework;
}
