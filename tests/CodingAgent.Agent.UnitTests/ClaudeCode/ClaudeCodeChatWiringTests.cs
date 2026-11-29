using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent.UnitTests.ClaudeCode;

public class ClaudeCodeChatWiringTests
{
    [Theory]
    [InlineData("claude", AgentProviderType.ClaudeCode)]
    [InlineData("Claude", AgentProviderType.ClaudeCode)]
    [InlineData("ClaudeCode", AgentProviderType.ClaudeCode)]
    [InlineData("opencode", AgentProviderType.OpenCode)]
    [InlineData("OpenCode", AgentProviderType.OpenCode)]
    [InlineData("kiro", AgentProviderType.KiroCli)]
    [InlineData("", AgentProviderType.KiroCli)]
    [InlineData(null, AgentProviderType.KiroCli)]
    public void ResolveChatProviderType_MapsTemplateAndProviderNames(string? value, AgentProviderType expected)
    {
        AgentChatModeRegistration.ResolveChatProviderType(value).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, "subscription")]
    [InlineData("", "subscription")]
    [InlineData("auto", "subscription")] // spec 056: auto is gone
    [InlineData("APIKEY", "apiKey")]
    [InlineData(" subscription ", "subscription")]
    [InlineData("other", "subscription")]
    public void AuthModes_Normalize_MapsToTheClosedSet(string? value, string expected)
    {
        ClaudeCodeAuthModes.Normalize(value).Should().Be(expected);
    }
}
