using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using CodingAgent.Agent.OpenCode;
using KiroCliLib.Core;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Property 2: a call's output is the text items of the session's last assistant message, joined with newlines, split
/// into lines (line endings normalized) and stripped of ANSI escapes; reasoning and tool items are not output.
/// Feature: opencode-agent-executor
/// </summary>
[Trait("Feature", "opencode-agent-executor")]
[Trait("Property", "2")]
public class OpenCodeResponsePartsPropertyTests
{
    [Property(Arbitrary = [typeof(ReplyTextArbitrary)], MaxTest = 20)]
    public async Task OnlyTextItemsAreOutput_JoinedWithNewlines_AnsiStripped(ReplyInput input)
    {
        var ctx = OpenCodeTestHelpers.CreateFake();
        ctx.Server.EnqueueRun(new FakeRun { Reply = input.Texts }); // the fake adds a reasoning item first

        var result = await ctx.Provider.ExecuteAsync(OpenCodeTestHelpers.CreateRequest(prompt: "test"), CancellationToken.None);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        var expected = string.Join("\n", input.Texts).ReplaceLineEndings("\n").Split('\n').Select(OpenCodeAgentProvider.StripAnsiEscapes).ToList();
        Assert.Equal(expected, result.OutputLines);
        Assert.DoesNotContain("thinking", result.OutputLines);
    }
}

public sealed class ReplyInput
{
    public required IReadOnlyList<string> Texts { get; init; }

    public override string ToString() => $"ReplyInput(Texts={Texts.Count})";
}

public static class ReplyTextArbitrary
{
    private static readonly string[] Fragments =
        ["Done.", "line one\nline two", "\u001b[31mred\u001b[0m text", "", "  indented", "trailing \n", "üñí 🚀", "a\r\nb"];

    public static Arbitrary<ReplyInput> ReplyInputArb() =>
        (from count in Gen.Choose(0, 4)
         from texts in Gen.ArrayOf(Gen.Elements(Fragments), count)
         select new ReplyInput { Texts = texts }).ToArbitrary();
}
