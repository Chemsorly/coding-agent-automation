using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.UnitTests;

public class InRunFallbackSetupTests
{
    private static ProviderConfig Config(string id, ProviderKind kind = ProviderKind.Agent) => new()
    {
        Id = id,
        DisplayName = id,
        Kind = kind,
        ProviderType = ProviderTypes.ClaudeCode,
        Settings = new Dictionary<string, string>(),
    };

    private static JobAssignmentMessage Assignment(ProviderConfig? fallback = null) => new()
    {
        JobId = "job-1",
        IssueIdentifier = "owner/repo#1",
        IssueDetail = new() { Description = "", Identifier = "owner/repo#1", Labels = [], Title = "Test", IsAuthorVerified = true },
        ParsedIssue = new() { AcceptanceCriteria = [], RequirementsSection = "" },
        IssueComments = [],
        RepoProviderConfigId = "repo-1",
        AgentProviderConfigId = "agent-1",
        ProviderConfigs = [],
        PipelineConfiguration = new(),
        InitiatedBy = "test",
        QualityGateConfigs = [],
        FallbackAgentConfig = fallback,
    };

    private static ConsolidationJobMessage Consolidation(
        IReadOnlyList<ProviderConfig> configs, ProviderConfig? fallback) => new()
        {
            JobId = "job-1",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = configs,
            PipelineConfiguration = new(),
            FallbackAgentConfig = fallback,
        };

    [Fact]
    public void For_AJobAssignmentWithAFallback_ReturnsTheSetupWithTheAgentConfigId()
    {
        var fallback = Config("fallback-1");

        var setup = InRunFallbackSetup.For(Assignment(fallback));

        setup.Should().NotBeNull();
        setup!.MainConfigId.Should().Be("agent-1");
        setup.Config.Should().BeSameAs(fallback);
    }

    [Fact]
    public void For_AJobAssignmentWithoutAFallback_ReturnsNull()
    {
        InRunFallbackSetup.For(Assignment()).Should().BeNull();
    }

    [Fact]
    public void For_AConsolidationJob_UsesTheFirstAgentConfigAsMain()
    {
        var main = Config("agent-first");
        var fallback = Config("fallback-1");

        var setup = InRunFallbackSetup.For(Consolidation([
            Config("repo-1", ProviderKind.Repository), main, Config("agent-second")], fallback));

        setup.Should().NotBeNull();
        setup!.MainConfigId.Should().Be("agent-first");
        setup.Config.Should().BeSameAs(fallback);
    }

    [Fact]
    public void For_NullAssignment_ThrowsArgumentNullException()
    {
        Action act = () => InRunFallbackSetup.For((JobAssignmentMessage)null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("job");
    }

    [Fact]
    public void For_NullConsolidationJob_ThrowsArgumentNullException()
    {
        Action act = () => InRunFallbackSetup.For((ConsolidationJobMessage)null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("job");
    }

    [Fact]
    public void For_AConsolidationJobWithoutAFallback_ReturnsNull()
    {
        InRunFallbackSetup.For(Consolidation([Config("agent-1")], null)).Should().BeNull();
    }

    [Fact]
    public void For_AConsolidationJobWithoutAnAgentConfig_ReturnsNull()
    {
        var configs = new[] { Config("repo-1", ProviderKind.Repository) };

        InRunFallbackSetup.For(Consolidation(configs, Config("fallback-1"))).Should().BeNull();
    }
}
