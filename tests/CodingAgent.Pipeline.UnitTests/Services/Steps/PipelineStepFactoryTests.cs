using AwesomeAssertions;
using CodingAgent.Pipeline.Services.Steps;

namespace CodingAgent.Pipeline.UnitTests.Services.Steps;

/// <summary>
/// Regression tests for <see cref="PipelineStepFactory"/> ensuring the shared core
/// implementation step sequence is correct and stable.
/// </summary>
public class PipelineStepFactoryTests
{
    // TODO: Add a regression test asserting that both PipelineOrchestrationService.BuildStepPipeline()
    // and LocalPipelineExecutor.BuildAgentStepPipeline() produce equivalent core step sequences
    // (the shared suffix after their respective prefixes). Currently these tests only verify the
    // factory in isolation; if a call site reverts to an inline list, these tests would still pass.
    [Fact]
    public void CreateCoreImplementationSteps_ReturnsExpectedStepSequence()
    {
        var steps = PipelineStepFactory.CreateCoreImplementationSteps();

        var stepNames = steps.Select(s => s.StepName).ToList();
        stepNames.Should().Equal(
            "DetectRework",
            "WritePrConversationContext",
            "WriteLinkedIssueContext",
            "CreateBranch",
            "VerifyBaseline",
            "AnalyzeCode",
            "AwaitBaseline",
            "GenerateCode",
            "CheckDroppedIdentifiers",
            "CloneProjectReviewRepositories",
            "ReviewCode",
            "RunQualityGates");
    }

    [Fact]
    public void CreateCoreImplementationSteps_ReturnsExpectedTypes()
    {
        var steps = PipelineStepFactory.CreateCoreImplementationSteps();

        steps.Should().HaveCount(12);
        steps[0].Should().BeOfType<DetectReworkStep>();
        steps[1].Should().BeOfType<WritePrConversationContextStep>();
        steps[2].Should().BeOfType<WriteLinkedIssueContextStep>();
        steps[3].Should().BeOfType<CreateBranchStep>();
        steps[4].Should().BeOfType<VerifyBaselineStep>();
        steps[5].Should().BeOfType<AnalyzeCodeStep>();
        steps[6].Should().BeOfType<AwaitBaselineStep>();
        steps[7].Should().BeOfType<GenerateCodeStep>();
        steps[8].Should().BeOfType<CheckDroppedIdentifiersStep>();
        steps[9].Should().BeOfType<CloneProjectReviewRepositoriesStep>();
        steps[10].Should().BeOfType<ReviewCodeStep>();
        steps[11].Should().BeOfType<RunQualityGatesStep>();
    }

    [Fact]
    public void CreateCoreImplementationSteps_ReturnsNewInstanceEachCall()
    {
        var steps1 = PipelineStepFactory.CreateCoreImplementationSteps();
        var steps2 = PipelineStepFactory.CreateCoreImplementationSteps();

        steps1.Should().NotBeSameAs(steps2);
    }
}
