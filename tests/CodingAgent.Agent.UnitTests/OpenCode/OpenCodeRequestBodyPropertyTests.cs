using System.Text.Json;
using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using AwesomeAssertions;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// What the provider sends to OpenCode v2: the prompt as <c>{"text": ...}</c> (Property 12), and the route's model and
/// effort as the session's model reference <c>{"providerID", "id", "variant"}</c> — set when the session is created, or
/// switched to before a resumed session's prompt (v2 takes no model on the prompt).
/// Feature: opencode-agent-executor
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "12")]
public class OpenCodeRequestBodyPropertyTests
{
    private const string RouteModel = "anthropic/claude-sonnet-4-20250514";
    private const string LightModelId = "anthropic/claude-haiku-4-5";

    /// <summary>
    /// Property 12: for any prompt string, the prompt request's body is <c>{"text": "&lt;prompt&gt;"}</c> with the
    /// exact input string (no escaping beyond JSON serialization) and no attachments.
    /// **Validates: Requirements 1.2, 3.4**
    /// </summary>
    [Property(Arbitrary = [typeof(PromptStringArbitrary)], MaxTest = 20)]
    public async Task RequestBody_ContainsExactPromptInCorrectStructure(PromptInput input)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: input.Prompt), CancellationToken.None);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var body = OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/prompt");
        Assert.Equal(input.Prompt, body.GetProperty("text").GetString());
        Assert.False(body.TryGetProperty("files", out _), "a prompt without images sends no files");
        Assert.False(body.TryGetProperty("model", out _), "v2 takes the model per session, not per prompt");
    }

    [Property(Arbitrary = [typeof(PromptStringArbitrary)], MaxTest = 10)]
    public async Task SessionCreate_CarriesTheConfiguredModelAsAModelRef_AndTheWorkspaceAsLocation(PromptInput input)
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel);
        var workspace = Path.GetFullPath(Path.GetTempPath());

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: input.Prompt, workspacePath: workspace), CancellationToken.None);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var create = OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/api/session");
        AssertModelRef(create, "anthropic", "claude-sonnet-4-20250514");
        Assert.Equal(workspace, create.GetProperty("location").GetProperty("directory").GetString());
    }

    [Fact]
    public async Task SessionCreate_NoModelConfigured_LeavesTheModelToTheServer()
    {
        var ctx = OpenCodeTestHelpers.CreateFake();

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);

        OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/api/session").TryGetProperty("model", out _).Should().BeFalse();
    }

    private static void AssertModelRef(JsonElement body, string providerId, string modelId, string? variant = null)
    {
        var model = body.GetProperty("model");
        Assert.Equal(providerId, model.GetProperty("providerID").GetString());
        Assert.Equal(modelId, model.GetProperty("id").GetString());
        if (variant is null)
            Assert.False(model.TryGetProperty("variant", out _), "no variant: the model's default");
        else
            Assert.Equal(variant, model.GetProperty("variant").GetString());
    }

    /// <summary>Runs one call and returns the model the session got: at creation, or by a model switch.</summary>
    private static async Task<JsonElement> SessionModelBodyAsync(FakeContext ctx, AgentRequest request, string? resumedSession = null)
    {
        if (resumedSession is not null)
        {
            // An explicit resume targets a session the server already has, made by someone else (no model the
            // provider knows of).
            using var client = ctx.Server.CreateClient("test");
            using var created = await client.PostAsync("/api/session", new StringContent("{}"));
            Assert.Equal(resumedSession, JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("id").GetString());
        }
        var result = await ctx.Provider.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var switches = ctx.Server.Requests.Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/model", StringComparison.Ordinal)).ToList();
        return resumedSession is not null || request.UseResume
            ? JsonDocument.Parse(switches.Last().Body!).RootElement
            : OpenCodeTestHelpers.BodyOf(ctx.Server.Requests, "POST", "/api/session");
    }

    [Property(Arbitrary = [typeof(PromptStringArbitrary)], MaxTest = 10)]
    public async Task LightCall_CarriesTheLightModel(PromptInput input)
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId);

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(prompt: input.Prompt, useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-haiku-4-5");
    }

    [Fact]
    public async Task LightFlagOnExplicitlyResumedCall_SwitchesTheSessionToTheRouteModel()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId);

        var body = await SessionModelBodyAsync(ctx,
            OpenCodeTestHelpers.CreateRequest(resumeSessionId: "ses_1", useLightTier: true), resumedSession: "ses_1");

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514");
    }

    [Fact]
    public async Task ResumedCallWithTheSameModel_DoesNotSwitchTheSessionsModel()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, variant: "high");

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(), CancellationToken.None);
        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useResume: true), CancellationToken.None);

        ctx.Server.Requests.Should().NotContain(r => r.Path.EndsWith("/model", StringComparison.Ordinal),
            "the session was created with the route's model");
        ctx.Server.Requests.Count(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task ResumedCallAfterALightCall_SwitchesBackToTheRouteModel()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId);

        await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(useLightTier: true), CancellationToken.None);
        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useResume: true, useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514");
    }

    [Fact]
    public async Task LightCall_UnsetLightModel_CarriesTheRouteModel()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel);

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514");
    }

    [Fact]
    public async Task NoLightFlag_CarriesTheRouteModel_EvenWhenALightModelIsSet()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId);

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514");
    }

    [Fact]
    public async Task LightCall_LightModelAuto_LeavesTheModelToTheServer_NotTheRoutes()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: "auto");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useLightTier: true));

        Assert.True(!body.TryGetProperty("model", out var model) || model.ValueKind == JsonValueKind.Null,
            "a light model of auto is a value, not unset");
    }

    [Fact]
    public async Task RouteEffort_IsTheModelsVariant()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, variant: "high");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514", variant: "high");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" auto ")]
    public async Task AutoOrNoEffort_LeavesTheVariantOut(string? effort)
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, variant: effort);

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514", variant: null);
    }

    [Fact]
    public async Task EffortWithoutAModel_IsAppliedToTheServersDefaultModel()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(variant: "max");
        ctx.Server.DefaultModel = ("opencode-go", "deepseek-v4.1-flash");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        AssertModelRef(body, "opencode-go", "deepseek-v4.1-flash", variant: "max");
    }

    [Fact]
    public async Task EffortWithoutAModel_FreshWorkspacesEmptyFirstAnswer_IsAskedAgain()
    {
        // OpenCode 2.5.1 answers the first request for a location it has not booted yet with "data": null.
        var ctx = OpenCodeTestHelpers.CreateFake(variant: "max");
        ctx.Server.DefaultModel = ("opencode-go", "deepseek-v4.1-flash");
        var first = true;
        ctx.Server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/model/default", StringComparison.Ordinal) || !first)
                return null;
            first = false;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"location":{"directory":"/ws"},"data":null}""") };
        };

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        AssertModelRef(body, "opencode-go", "deepseek-v4.1-flash", variant: "max");
    }

    [Fact]
    public async Task EffortWithoutAModel_EmptyDefaultModelAnswer_IsAskedAtMostFourTimes()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(variant: "max");
        var attempts = 0;
        ctx.Server.Intercept = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/model/default", StringComparison.Ordinal))
                return null;
            attempts++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"location":{"directory":"/ws"},"data":null}""")
            };
        };

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        attempts.Should().Be(4);
        body.TryGetProperty("model", out _).Should().BeFalse();
    }

    [Fact]
    public async Task EffortWithoutAModel_ServerHasNoDefault_LeavesBothToTheServer()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(variant: "max");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest());

        body.TryGetProperty("model", out _).Should().BeFalse();
    }

    [Fact]
    public async Task LightCall_SendsTheLightEffort()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId, variant: "max", lightEffort: "low");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-haiku-4-5", variant: "low");
    }

    [Fact]
    public async Task LightCall_WithoutALightEffort_SendsTheRoutesVariant()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId, variant: "max");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-haiku-4-5", variant: "max");
    }

    [Fact]
    public async Task LightCall_LightEffortAuto_LeavesTheVariantOut_NotTheRoutes()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, variant: "max", lightEffort: "auto");

        var body = await SessionModelBodyAsync(ctx, OpenCodeTestHelpers.CreateRequest(useLightTier: true));

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514", variant: null);
    }

    [Fact]
    public async Task ResumedCall_KeepsTheRoutesVariant_EvenWithALightEffort()
    {
        var ctx = OpenCodeTestHelpers.CreateFake(model: RouteModel, variant: "max", lightEffort: "low");

        var body = await SessionModelBodyAsync(ctx,
            OpenCodeTestHelpers.CreateRequest(resumeSessionId: "ses_1", useLightTier: true), resumedSession: "ses_1");

        AssertModelRef(body, "anthropic", "claude-sonnet-4-20250514", variant: "max");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("auto", null)]
    [InlineData("AUTO", null)]
    [InlineData(" auto ", null)]
    [InlineData(" high ", "high")]
    public void VariantOf_AutoOrBlank_IsNull_AndRealEffortIsTrimmed(string? effort, string? expected)
        => OpenCodeModelRef.VariantOf(effort).Should().Be(expected);

    [Fact]
    public void Variant_IsExposed_AndNullForAuto()
    {
        Assert.Equal("high", OpenCodeTestHelpers.CreateFake(variant: "high").Provider.Variant);
        Assert.Null(OpenCodeTestHelpers.CreateFake(variant: "auto").Provider.Variant);
        Assert.Null(OpenCodeTestHelpers.CreateFake().Provider.LightEffort);
        Assert.Equal("auto", OpenCodeTestHelpers.CreateFake(lightEffort: "auto").Provider.LightEffort);
    }

    [Fact]
    public void LightModel_IsExposed_AndNullWhenUnset()
    {
        Assert.Equal(LightModelId, OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId).Provider.LightModel);
        Assert.Null(OpenCodeTestHelpers.CreateFake(model: RouteModel).Provider.LightModel);
        Assert.Equal(RouteModel, OpenCodeTestHelpers.CreateFake(model: RouteModel, lightModel: LightModelId).Provider.Model);
    }
}

public sealed class PromptInput
{
    public required string Prompt { get; init; }

    public override string ToString()
    {
        var display = Prompt.Length > 50 ? Prompt[..50] + "..." : Prompt;
        return $"PromptInput(Length={Prompt.Length}, Preview=\"{display}\")";
    }
}

/// <summary>
/// FsCheck arbitrary generators for prompt string property tests.
/// Generates diverse prompt strings including special characters, unicode, empty strings,
/// and multi-line content to verify JSON serialization correctness.
/// </summary>
public static class PromptStringArbitrary
{
    /// <summary>
    /// Printable ASCII characters for basic prompt content.
    /// </summary>
    private static readonly char[] AsciiChars =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 .,;:!?-_=+()[]{}/<>@#$%^&*~`'\""
            .ToCharArray();

    /// <summary>
    /// Special characters that test JSON escaping (quotes, backslashes, control chars).
    /// </summary>
    private static readonly char[] SpecialChars =
        ['"', '\\', '/', '\n', '\r', '\t', '\b', '\f'];

    /// <summary>
    /// Unicode characters from various scripts to test encoding correctness.
    /// </summary>
    private static readonly string[] UnicodeStrings =
    [
        "こんにちは",    // Japanese
        "你好世界",      // Chinese
        "مرحبا",        // Arabic
        "Привет",       // Russian
        "🚀🎉💻",      // Emoji
        "café",         // Accented Latin
        "naïve",        // Diaeresis
        "Ñoño",         // Spanish
        "∑∏∫√",         // Math symbols
        "→←↑↓",         // Arrows
    ];

    /// <summary>
    /// Generates a basic ASCII prompt string.
    /// </summary>
    private static Gen<string> AsciiPromptGen()
    {
        return
            from len in Gen.Choose(1, 100)
            from chars in Gen.ArrayOf(Gen.Elements(AsciiChars), len)
            select new string(chars);
    }

    /// <summary>
    /// Generates a prompt with special characters that require JSON escaping.
    /// </summary>
    private static Gen<string> SpecialCharPromptGen()
    {
        var allChars = AsciiChars.Concat(SpecialChars).ToArray();
        return
            from len in Gen.Choose(1, 60)
            from chars in Gen.ArrayOf(Gen.Elements(allChars), len)
            select new string(chars);
    }

    /// <summary>
    /// Generates a prompt containing unicode characters.
    /// </summary>
    private static Gen<string> UnicodePromptGen()
    {
        return
            from prefix in AsciiPromptGen()
            from unicode in Gen.Elements(UnicodeStrings)
            from suffix in AsciiPromptGen()
            select $"{prefix} {unicode} {suffix}";
    }

    /// <summary>
    /// Generates a multi-line prompt (contains newlines).
    /// </summary>
    private static Gen<string> MultiLinePromptGen()
    {
        return
            from lineCount in Gen.Choose(2, 5)
            from lines in Gen.ArrayOf(AsciiPromptGen(), lineCount)
            select string.Join("\n", lines);
    }

    /// <summary>
    /// Generates an empty string prompt.
    /// </summary>
    private static Gen<string> EmptyPromptGen()
    {
        return Gen.Constant(string.Empty);
    }

    /// <summary>
    /// Generates diverse prompt strings covering ASCII, special chars, unicode,
    /// multi-line, and empty strings.
    /// </summary>
    public static Arbitrary<PromptInput> PromptInputArb()
    {
        var gen = Gen.Frequency(
            (4, AsciiPromptGen()),
            (3, SpecialCharPromptGen()),
            (2, UnicodePromptGen()),
            (2, MultiLinePromptGen()),
            (1, EmptyPromptGen())
        ).Select(prompt => new PromptInput { Prompt = prompt });

        return gen.ToArbitrary();
    }
}
