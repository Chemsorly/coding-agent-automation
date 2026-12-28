using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Tests for <see cref="PipelineRunTypeExtensions"/>.
/// </summary>
public sealed class PipelineRunTypeExtensionsTests
{
    [Fact]
    public void IsPullRequestRun_IsTrueForReviewAndReworkOnly()
    {
        Enum.GetValues<PipelineRunType>().Where(t => t.IsPullRequestRun())
            .Should().Equal(PipelineRunType.Review, PipelineRunType.Rework);
    }
}
