using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The variants (OpenCode's effort) of each model, read from <c>opencode models &lt;provider&gt; --verbose</c> (shape
/// as OpenCode 1.18.35 prints it), and the lister that adds them to the config's models.
/// </summary>
public sealed class OpenCodeModelVariantsTests
{
    /// <summary>Two models as OpenCode 1.18.35 prints them, shortened; the second has no variants.</summary>
    internal const string VerboseOutput = """
        opencode-go/deepseek-v4.1-flash
        {
          "id": "deepseek-v4.1-flash",
          "api": { "id": "deepseek-v4.1-flash", "npm": "@ai-sdk/openai-compatible", "url": "https://opencode.ai/zen/go/v1" },
          "name": "DeepSeek V4.1 Flash",
          "providerID": "opencode-go",
          "cost": { "input": 0, "output": 0, "cache": { "read": 0, "write": 0 } },
          "variants": {
            "low": { "reasoningEffort": "low" },
            "high": { "reasoningEffort": "high" },
            "max": { "reasoningEffort": "max" }
          }
        }
        opencode-go/glm-5.2
        {
          "id": "glm-5.2",
          "name": "GLM-5.2 {not a header}",
          "variants": {}
        }
        opencode-go/kimi-k3
        {
          "id": "kimi-k3",
          "variants": { "max": { "reasoningEffort": "max" } }
        }

        """;

    [Fact]
    public void Parse_ReadsEachModelsVariantNames_InOrder()
    {
        var variants = OpenCodeModelVariants.Parse(VerboseOutput);

        variants.Keys.Should().Equal("opencode-go/deepseek-v4.1-flash", "opencode-go/glm-5.2", "opencode-go/kimi-k3");
        variants["opencode-go/deepseek-v4.1-flash"].Should().Equal("low", "high", "max");
        variants["opencode-go/glm-5.2"].Should().BeEmpty();
        variants["opencode-go/kimi-k3"].Should().Equal("max");
    }

    [Fact]
    public void Parse_CrLfOutput_ReadsTheSame()
        => OpenCodeModelVariants.Parse(VerboseOutput.ReplaceLineEndings("\r\n"))["opencode-go/kimi-k3"].Should().Equal("max");

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("Error: no such provider\n")]
    [InlineData("{\"variants\":{}}\n")]
    public void Parse_OutputWithoutModels_GivesNothing(string output)
        => OpenCodeModelVariants.Parse(output).Should().BeEmpty();

    [Fact]
    public void Parse_TruncatedJson_KeepsTheModelsReadBefore()
    {
        var cut = VerboseOutput[..VerboseOutput.IndexOf("\"id\": \"kimi-k3\"", StringComparison.Ordinal)];

        OpenCodeModelVariants.Parse(cut).Keys.Should().Equal("opencode-go/deepseek-v4.1-flash", "opencode-go/glm-5.2");
    }

    // ── Lister ─────────────────────────────────────────────────────────

    private const string GoConfig = """
        {"provider":{
          "opencode-go":{"models":{"deepseek-v4.1-flash":{},"kimi-k3":{},"glm-5.2":{}}},
          "local":{"models":{"m1":{"name":"M One"}}}
        }}
        """;

    [Fact]
    public async Task Lister_AddsEachConfigModelsVariants_FromItsProvidersModelsCommand()
    {
        var asked = new List<string>();
        var lister = new OpenCodeConfigModelLister(
            _ => GoConfig, _ => null,
            (provider, _) =>
            {
                asked.Add(provider);
                return Task.FromResult<string?>(provider == "opencode-go" ? VerboseOutput : null);
            });

        var models = await lister.ListModelsAsync(CancellationToken.None);

        asked.Should().Equal("opencode-go", "local");
        models.Select(m => m.ModelId).Should().Equal(
            "opencode-go/deepseek-v4.1-flash", "opencode-go/kimi-k3", "opencode-go/glm-5.2", "local/m1");
        models[0].Efforts.Should().Equal("low", "high", "max");
        models[1].Efforts.Should().Equal("max");
        models[2].Efforts.Should().BeNull("a model without variants has no efforts");
        models[3].Efforts.Should().BeNull("the command failed for that provider");
        models[3].Description.Should().Be("M One");
    }

    [Fact]
    public async Task Lister_ListsOnlyTheConfigsModels_NotTheWholeCatalogue()
    {
        var lister = new OpenCodeConfigModelLister(
            _ => """{"provider":{"opencode-go":{"models":{"kimi-k3":{}}}}}""", _ => null,
            (_, _) => Task.FromResult<string?>(VerboseOutput));

        (await lister.ListModelsAsync(CancellationToken.None)).Select(m => m.ModelId).Should().Equal("opencode-go/kimi-k3");
    }

    [Fact]
    public async Task Lister_WithoutTheModelsCommand_ListsTheModelsWithoutEfforts()
    {
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null);

        (await lister.ListModelsAsync(CancellationToken.None)).Should().AllSatisfy(m => m.Efforts.Should().BeNull());
    }
}
