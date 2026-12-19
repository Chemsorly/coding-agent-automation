using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Agent.UnitTests;

public class FallbackRelaySinkTests
{
    [Fact]
    public void TheSink_NamesTheFallbacksModelOnTheRun_AndReportsTheSwitch_Spec061Req4_8()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            ModelName = "main-model",
        };
        var current = "main-model";
        var provider = new Mock<IAgentProvider>();
        provider.SetupGet(p => p.Model).Returns(() => current);
        var sent = new List<PipelineRunEventReport>();
        var report = new CredentialFallbackReport(
            new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "usage limit"), "codegen", DateTimeOffset.UtcNow);

        var sink = LocalPipelineExecutor.FallbackRelaySink(run, provider.Object, sent.Add);
        run.ModelName.Should().Be("main-model");
        current = "fallback-model";
        sink(report);

        run.ModelName.Should().Be("fallback-model");
        sent.Should().ContainSingle();
        sent[0].Kind.Should().Be(PipelineRunEventKind.CredentialFallback);
        sent[0].Fallback.Should().BeSameAs(report);
    }
}
