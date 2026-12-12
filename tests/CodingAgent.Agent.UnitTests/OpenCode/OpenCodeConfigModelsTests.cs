using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Spec 058 D3, D4, req 2.7, 10.1 T4, DD7: the OpenCode model list is the models the config defines under
/// <c>provider.&lt;id&gt;.models</c>; nothing else of the config leaves the pod.
/// </summary>
public sealed class OpenCodeConfigModelsTests
{
    internal const string Canary = "sk-test-canary-058";

    /// <summary>A made-up config whose secret-bearing fields all carry <see cref="Canary"/> (T4).</summary>
    internal const string CanaryConfig = $$"""
        {
          "$schema": "https://opencode.ai/config.json",
          "provider": {
            "inferx": {
              "npm": "@ai-sdk/openai-compatible",
              "options": {
                "baseURL": "https://{{Canary}}.example.invalid/v1",
                "apiKey": "{{Canary}}",
                "headers": { "Authorization": "Bearer {{Canary}}" }
              },
              "models": {
                "deepseek-v4.1-flash": { "name": "DeepSeek V4.1 Flash" },
                "deepseek-v4.1": {}
              }
            },
            "openrouter": {
              "options": { "apiKey": "{{Canary}}" },
              "models": { "qwen/qwen3-coder:free": { "name": "Qwen3 Coder" } }
            }
          }
        }
        """;

    [Fact]
    public void Parse_TwoProvidersThreeModels_ListsProviderSlashModel_LabelledWithName_Req2_7()
    {
        var models = OpenCodeConfigModels.Parse(CanaryConfig);

        models.Select(m => m.ModelId).Should().Equal(
            "inferx/deepseek-v4.1-flash", "inferx/deepseek-v4.1", "openrouter/qwen/qwen3-coder:free");
        models.Select(m => m.Description).Should().Equal("DeepSeek V4.1 Flash", "", "Qwen3 Coder");
    }

    // T4: no entry or label carries any other config field.
    [Fact]
    public void Parse_TheCanaryConfig_NoEntryOrLabelContainsTheCanary_T4()
    {
        var models = OpenCodeConfigModels.Parse(CanaryConfig);

        models.Should().NotContain(m => m.ModelId.Contains(Canary) || m.Description.Contains(Canary));
    }

    [Theory]
    [InlineData("""{"provider":{}}""")]
    [InlineData("""{"model":"inferx/deepseek-v4.1"}""")]
    [InlineData("{\"provider\":{\"inferx\":{\"options\":{\"apiKey\":\"" + Canary + "\"}}}}")]
    [InlineData("""{"provider":{"inferx":{"models":["not","an","object"]}}}""")]
    public void Parse_NoModels_ThrowsTheNoModelsText_Req2_7(string json)
    {
        var act = () => OpenCodeConfigModels.Parse(json);

        act.Should().Throw<AgentModelListException>()
            .Which.Message.Should().Be("The OpenCode config defines no models under provider.<id>.models");
    }

    [Fact]
    public void Parse_InvalidJson_ThrowsWithoutAnExcerpt_T4()
    {
        var act = () => OpenCodeConfigModels.Parse($$"""{"provider": {"x": {"options": {"apiKey": "{{Canary}}" """);

        act.Should().Throw<AgentModelListException>()
            .Which.Message.Should().Be("The OpenCode config is not valid JSON");
    }

    [Fact]
    public void Parse_AcceptsJsoncCommentsAndTrailingCommas()
    {
        const string json = """
            {
              // the providers
              "provider": { "local": { "models": { "m1": {}, }, }, },
            }
            """;

        OpenCodeConfigModels.Parse(json).Select(m => m.ModelId).Should().Equal("local/m1");
    }

    [Fact]
    public void Parse_ReadsOpenCodeV2sNativeProvidersKey_NextToTheV1One()
    {
        const string json = """
            {
              "provider": { "v1": { "models": { "a": { "name": "A" } } } },
              "providers": { "v2": { "models": { "b": { "name": "B" } } } }
            }
            """;

        OpenCodeConfigModels.Parse(json).Select(m => (m.ModelId, m.Description)).Should().Equal(("v1/a", "A"), ("v2/b", "B"));
    }

    // ── OpenCodeConfigModelLister ──────────────────────────────────────

    [Fact]
    public async Task Lister_PrefersTheEnvironmentOverTheFile_DD7()
    {
        var lister = new OpenCodeConfigModelLister(
            name => name == "OPENCODE_CONFIG_CONTENT" ? """{"provider":{"env":{"models":{"m":{}}}}}""" : null,
            _ => """{"provider":{"file":{"models":{"m":{}}}}}""");

        (await lister.ListModelsAsync(CancellationToken.None)).Select(m => m.ModelId).Should().Equal("env/m");
    }

    [Fact]
    public async Task Lister_UsesTheEntrypointsFile_WhenTheEnvironmentIsEmpty_DD7()
    {
        string? readPath = null;
        var lister = new OpenCodeConfigModelLister(
            _ => "",
            path => { readPath = path; return """{"provider":{"file":{"models":{"m":{}}}}}"""; });

        (await lister.ListModelsAsync(CancellationToken.None)).Select(m => m.ModelId).Should().Equal("file/m");
        readPath.Should().Be("/home/ubuntu/.config/opencode/opencode.json");
    }

    [Fact]
    public async Task Lister_WithoutAConfig_ThrowsNoConfig_DD7()
    {
        var lister = new OpenCodeConfigModelLister(_ => null, _ => null);

        var act = () => lister.ListModelsAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<AgentModelListException>()).Which.Message.Should().Be("No OpenCode config in the pod");
    }
}
