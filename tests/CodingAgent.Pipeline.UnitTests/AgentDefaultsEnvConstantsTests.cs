using AwesomeAssertions;
using CodingAgent.Pipeline;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Verifies that <see cref="AgentDefaults"/> exposes the correct environment-variable name
/// constants, so every caller that replaces a string literal with the constant reads the same
/// variable.
/// </summary>
public class AgentDefaultsEnvConstantsTests
{
    [Fact]
    public void EnvServiceVersion_HasCorrectValue()
    {
        AgentDefaults.EnvServiceVersion.Should().Be("SERVICE_VERSION");
    }

    [Fact]
    public void EnvOtelServiceName_HasCorrectValue()
    {
        AgentDefaults.EnvOtelServiceName.Should().Be("OTEL_SERVICE_NAME");
    }

    [Fact]
    public void EnvLogLevel_HasCorrectValue()
    {
        // Regression guard: the existing constant must not be changed.
        AgentDefaults.EnvLogLevel.Should().Be("LOG_LEVEL");
    }

    [Fact]
    public void EnvOrchestratorUrl_HasCorrectValue()
    {
        AgentDefaults.EnvOrchestratorUrl.Should().Be("ORCHESTRATOR_URL");
    }

    [Fact]
    public void EnvAgentApiKey_HasCorrectValue()
    {
        AgentDefaults.EnvAgentApiKey.Should().Be("AGENT_API_KEY");
    }

    [Fact]
    public void EnvAgentId_HasCorrectValue()
    {
        AgentDefaults.EnvAgentId.Should().Be("AGENT_ID");
    }
}
