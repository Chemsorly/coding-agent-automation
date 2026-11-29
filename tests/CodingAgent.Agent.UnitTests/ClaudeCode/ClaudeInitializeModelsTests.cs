using AwesomeAssertions;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests.ClaudeCode;

/// <summary>
/// Spec 058 D2, req 2.6, DV1, DD7: <see cref="ClaudeInitializeModels"/> reads the models from Claude Code's answer to
/// the stream-json <c>initialize</c> request.
/// </summary>
public sealed class ClaudeInitializeModelsTests
{
    // Recorded 2026-11-29 in agent26-claude:local (Claude Code 2.1.296) with the DV1 command, trimmed to the fields
    // the parser reads (commands and agents emptied, request id set to the lister's). Without a credential:
    internal const string NoTokenAnswer = """
        {"type":"control_response","response":{"subtype":"success","request_id":"models-1","response":{"commands":[],"models":[{"value":"default","resolvedModel":"claude-opus-5-5","displayName":"Default (recommended)","description":"Use the default model (currently Opus 5.5) · $4/$20 per Mtok"},{"value":"opus","resolvedModel":"claude-opus-5-5","displayName":"Opus","description":"Opus 5.5 · Best for everyday, complex tasks · $4/$20 per Mtok"},{"value":"fable","resolvedModel":"claude-fable-5-1","displayName":"Fable","description":"Fable 5.1 · Most capable for your hardest and longest-running tasks · $10/$50 per Mtok"},{"value":"sonnet","resolvedModel":"claude-sonnet-5-5","displayName":"Sonnet","description":"Sonnet 5.5 · Efficient for routine tasks · $2/$10 per Mtok"},{"value":"haiku","resolvedModel":"claude-haiku-5-5","displayName":"Haiku","description":"Haiku 5.5 · Fastest for quick answers · $0.10/$0.50 per Mtok ($0.50/$2.50 for prompts over 100k)"}],"account":{"tokenSource":"none","apiProvider":"firstParty"},"claude_code_version":"2.1.296"}}}
        """;

    // With CLAUDE_CODE_OAUTH_TOKEN=sk-ant-oat01-invalid (the handshake does not check it, DV1):
    internal const string TokenAnswer = """
        {"type":"control_response","response":{"subtype":"success","request_id":"models-1","response":{"commands":[],"models":[{"value":"default","resolvedModel":"claude-sonnet-5-5","displayName":"Default (recommended)","description":"Sonnet 5.5 · Efficient for routine tasks"},{"value":"sonnet","resolvedModel":"claude-sonnet-5-5","displayName":"Sonnet","description":"Sonnet 5.5 · Efficient for routine tasks"},{"value":"fable","resolvedModel":"claude-fable-5-1","displayName":"Fable","description":"Fable 5.1 · Most capable for your hardest and longest-running tasks"},{"value":"opus","resolvedModel":"claude-opus-5-5","displayName":"Opus","description":"Opus 5.5 · Best for everyday, complex tasks"},{"value":"haiku","resolvedModel":"claude-haiku-5-5","displayName":"Haiku","description":"Haiku 5.5 · Fastest for quick answers"}],"account":{"tokenSource":"CLAUDE_CODE_OAUTH_TOKEN","apiProvider":"firstParty"},"claude_code_version":"2.1.296"}}}
        """;

    [Fact]
    public void Parse_WithoutACredential_ThrowsTheNoCredentialText_DV1()
    {
        var act = () => ClaudeInitializeModels.Parse(NoTokenAnswer);

        act.Should().Throw<AgentModelListException>().WithMessage(
            "No Claude credential in the pod: set claude-oauth-token or claude-api-key in the agent Secret");
    }

    [Fact]
    public void Parse_WithAToken_ListsTheAliasesThenTheResolvedIds_Req2_6()
    {
        var models = ClaudeInitializeModels.Parse(TokenAnswer)!;

        models.Select(m => m.ModelId).Should().Equal(
            "sonnet", "fable", "opus", "haiku",
            "claude-sonnet-5-5", "claude-fable-5-1", "claude-opus-5-5", "claude-haiku-5-5");
        models.Select(m => m.Description).Should().Equal(
            "Sonnet → claude-sonnet-5-5", "Fable → claude-fable-5-1", "Opus → claude-opus-5-5", "Haiku → claude-haiku-5-5",
            "Sonnet", "Fable", "Opus", "Haiku");
    }

    [Fact]
    public void Parse_AnErrorAnswer_ThrowsItsError_DD7()
    {
        const string line = """{"type":"control_response","response":{"subtype":"error","request_id":"models-1","error":"Unknown control request"}}""";

        var act = () => ClaudeInitializeModels.Parse(line);

        act.Should().Throw<AgentModelListException>().WithMessage("Unknown control request");
    }

    [Theory]
    [InlineData("""{"type":"system","subtype":"init","model":"claude-sonnet-5-5"}""")]
    [InlineData("""{"type":"control_response","response":{"subtype":"success","request_id":"other","response":{}}}""")]
    [InlineData("not json control_response")]
    [InlineData("")]
    public void Parse_AnyOtherLine_ReturnsNull_DD7(string line) =>
        ClaudeInitializeModels.Parse(line).Should().BeNull();

    [Fact]
    public void Parse_AnAliasWithoutAResolvedModel_IsLabelledWithItsDisplayName()
    {
        const string line = """{"type":"control_response","response":{"subtype":"success","request_id":"models-1","response":{"models":[{"value":"best","displayName":"Best"}],"account":{"tokenSource":"ANTHROPIC_API_KEY"}}}}""";

        var model = ClaudeInitializeModels.Parse(line)!.Single();

        model.ModelId.Should().Be("best");
        model.Description.Should().Be("Best");
    }
}
