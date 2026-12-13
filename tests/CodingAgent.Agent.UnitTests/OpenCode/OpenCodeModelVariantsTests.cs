using AwesomeAssertions;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The variants (OpenCode's effort) of each model, read from the OpenCode v2 server's model list (<c>GET /api/model</c>,
/// shape as OpenCode 2.5.1 answers it), and the lister that adds them to the config's models.
/// </summary>
public sealed class OpenCodeModelVariantsTests
{
    /// <summary>Three models as OpenCode 2.5.1 lists them, shortened; the second has no variants.</summary>
    internal const string ModelList = """
        {"location":{"directory":"/app"},"data":[
          {"id":"deepseek-v4.1-flash","modelID":"deepseek-v4.1-flash","providerID":"opencode-go","name":"DeepSeek V4.1 Flash",
           "settings":{"apiKey":"sk-not-to-be-read","baseURL":"https://opencode.ai/zen/go/v1"},
           "variants":[{"id":"low","settings":{"reasoningEffort":"low"}},{"id":"high","settings":{"reasoningEffort":"high"}},{"id":"max","settings":{"reasoningEffort":"max"}}]},
          {"id":"glm-5.2","providerID":"opencode-go","name":"GLM-5.2","variants":[]},
          {"id":"kimi-k3","providerID":"opencode-go","variants":[{"id":"max","settings":{}}]}
        ]}
        """;

    [Fact]
    public void Parse_ReadsEachModelsVariantIds_InOrder()
    {
        var variants = OpenCodeModelVariants.Parse(ModelList);

        variants.Keys.Should().Equal("opencode-go/deepseek-v4.1-flash", "opencode-go/glm-5.2", "opencode-go/kimi-k3");
        variants["opencode-go/deepseek-v4.1-flash"].Should().Equal("low", "high", "max");
        variants["opencode-go/glm-5.2"].Should().BeEmpty();
        variants["opencode-go/kimi-k3"].Should().Equal("max");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData("<!doctype html><html></html>")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":[{"variants":[{"id":"x"}]}]}""")]
    [InlineData("""{"location":{},"data":[{"id":"m","provid""")]
    public void Parse_BodyWithoutModels_GivesNothing(string body)
        => OpenCodeModelVariants.Parse(body).Should().BeEmpty();

    // ── Lister ─────────────────────────────────────────────────────────

    private const string GoConfig = """
        {"provider":{
          "opencode-go":{"models":{"deepseek-v4.1-flash":{},"kimi-k3":{},"glm-5.2":{}}},
          "local":{"models":{"m1":{"name":"M One"}}}
        }}
        """;

    /// <summary>The server's list with both providers of <see cref="GoConfig"/>; <c>local/m1</c> has no variants.</summary>
    private const string GoAndLocalList = """
        {"location":{"directory":"/app"},"data":[
          {"id":"deepseek-v4.1-flash","providerID":"opencode-go","variants":[{"id":"low","settings":{}},{"id":"high","settings":{}},{"id":"max","settings":{}}]},
          {"id":"glm-5.2","providerID":"opencode-go","variants":[]},
          {"id":"kimi-k3","providerID":"opencode-go","variants":[{"id":"max","settings":{}}]},
          {"id":"m1","providerID":"local","variants":[]}
        ]}
        """;

    [Fact]
    public async Task Lister_AddsEachConfigModelsVariants_FromTheServersModelList()
    {
        var calls = 0;
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null,
            _ => { calls++; return Task.FromResult<string?>(GoAndLocalList); });

        var models = await lister.ListModelsAsync(CancellationToken.None);

        calls.Should().Be(1, "one list covers every provider");
        models.Select(m => m.ModelId).Should().Equal(
            "opencode-go/deepseek-v4.1-flash", "opencode-go/kimi-k3", "opencode-go/glm-5.2", "local/m1");
        models[0].Efforts.Should().Equal("low", "high", "max");
        models[1].Efforts.Should().Equal("max");
        models[2].Efforts.Should().BeNull("a model without variants has no efforts");
        models[3].Efforts.Should().BeNull("the server lists that model without variants");
        models[3].Description.Should().Be("M One");
    }

    [Fact]
    public async Task Lister_ListsOnlyTheConfigsModels_NotTheWholeCatalogue()
    {
        var lister = new OpenCodeConfigModelLister(
            _ => """{"provider":{"opencode-go":{"models":{"kimi-k3":{}}}}}""", _ => null,
            _ => Task.FromResult<string?>(ModelList));

        (await lister.ListModelsAsync(CancellationToken.None)).Select(m => m.ModelId).Should().Equal("opencode-go/kimi-k3");
    }

    [Fact]
    public async Task Lister_FirstAnswerIsTheEmptySnapshotOfAFreshServer_AsksAgain()
    {
        // OpenCode 2.5.1 answers the first request for a location it has not booted yet with "data": [].
        var answers = new Queue<string>(["""{"location":{"directory":"/app"},"data":[]}""", GoAndLocalList]);
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null, _ => Task.FromResult<string?>(answers.Dequeue()))
        {
            ServerListRetryDelay = TimeSpan.FromMilliseconds(1)
        };

        var models = await lister.ListModelsAsync(CancellationToken.None);

        models[0].Efforts.Should().Equal("low", "high", "max");
        answers.Should().BeEmpty();
    }

    [Fact]
    public async Task Lister_ServerKeepsAnsweringEmpty_GivesUpAfterAFewAttempts_WithoutEfforts()
    {
        var calls = 0;
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null,
            _ => { calls++; return Task.FromResult<string?>("""{"data":[]}"""); })
        {
            ServerListRetryDelay = TimeSpan.FromMilliseconds(1)
        };

        (await lister.ListModelsAsync(CancellationToken.None)).Should().AllSatisfy(m => m.Efforts.Should().BeNull());
        calls.Should().Be(OpenCodeConfigModelLister.ServerListAttempts);
    }

    [Fact]
    public async Task Lister_ServerUnreachable_ListsTheModelsWithoutEfforts()
    {
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null, _ => Task.FromResult<string?>(null));

        (await lister.ListModelsAsync(CancellationToken.None)).Should().AllSatisfy(m => m.Efforts.Should().BeNull());
    }

    [Fact]
    public async Task Lister_WithoutTheServer_ListsTheModelsWithoutEfforts()
    {
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null);

        (await lister.ListModelsAsync(CancellationToken.None)).Should().AllSatisfy(m => m.Efforts.Should().BeNull());
    }

    [Fact]
    public async Task Lister_FirstAnswersLackTheConfigsProvider_AsksAgainUntilItIsListed()
    {
        const string config = """{"provider":{"commandcode":{"models":{"deepseek/deepseek-v4.1-flash":{}}}}}""";
        var answers = new Queue<string>([
            """{"location":{"directory":"/app"},"data":[]}""",
            """{"data":[{"id":"big-pickle","providerID":"opencode","variants":[]}]}""",
            """{"data":[{"id":"big-pickle","providerID":"opencode","variants":[]},{"id":"deepseek/deepseek-v4.1-flash","providerID":"commandcode","variants":[{"id":"low","settings":{}},{"id":"high","settings":{}},{"id":"max","settings":{}}]}]}""",
        ]);
        var lister = new OpenCodeConfigModelLister(_ => config, _ => null, _ => Task.FromResult<string?>(answers.Dequeue()))
        {
            ServerListRetryDelay = TimeSpan.FromMilliseconds(1)
        };

        var models = await lister.ListModelsAsync(CancellationToken.None);

        models.Should().ContainSingle().Which.ModelId.Should().Be("commandcode/deepseek/deepseek-v4.1-flash");
        models[0].Efforts.Should().Equal("low", "high", "max");
        answers.Should().BeEmpty();
    }

    [Fact]
    public async Task Lister_AConfigProviderNeverAppears_GivesUpAfterServerListAttempts_KeepsTheOthersVariants()
    {
        var calls = 0;
        var lister = new OpenCodeConfigModelLister(_ => GoConfig, _ => null,
            _ => { calls++; return Task.FromResult<string?>(ModelList); })
        {
            ServerListRetryDelay = TimeSpan.FromMilliseconds(1)
        };

        var models = await lister.ListModelsAsync(CancellationToken.None);

        calls.Should().Be(OpenCodeConfigModelLister.ServerListAttempts);
        models.Single(m => m.ModelId == "opencode-go/deepseek-v4.1-flash").Efforts.Should().Equal("low", "high", "max");
        models.Single(m => m.ModelId == "local/m1").Efforts.Should().BeNull();
    }

    [Theory]
    [InlineData("commandcode/deepseek/deepseek-v4.1-flash", "commandcode")]
    [InlineData("opencode-go/kimi-k3", "opencode-go")]
    [InlineData("noslash", "noslash")]
    public void ProviderOf_IsThePartBeforeTheFirstSlash(string modelId, string provider)
        => OpenCodeConfigModelLister.ProviderOf(modelId).Should().Be(provider);
}
