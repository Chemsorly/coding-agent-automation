using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for <see cref="StackLabelRules"/>.</summary>
public class StackLabelRulesTests
{
    [Fact]
    public void Labels_AreTrimmedAndDistinct()
    {
        StackLabelRules.Normalize([" dotnet ", "DOTNET", "", null, "blazor"]).Labels.Should().Equal("dotnet", "blazor");
        StackLabelRules.Normalize(null).Should().BeEquivalentTo((Array.Empty<string>(), (string?)null));
    }

    [Fact]
    public void TooMany_OrTooLong_IsRefused()
    {
        StackLabelRules.Normalize(Enumerable.Range(0, 20).Select(i => $"l{i}")).Error.Should().BeNull();
        StackLabelRules.Normalize(Enumerable.Range(0, 21).Select(i => $"l{i}")).Error.Should().Be("A repository can have at most 20 stack labels.");
        StackLabelRules.Normalize([new string('x', 50)]).Error.Should().BeNull();
        StackLabelRules.Normalize([new string('x', 51)]).Error.Should().Be("A stack label can have at most 50 characters and no control characters.");
        StackLabelRules.Normalize(["a\nb"]).Error.Should().NotBeNull();
    }
}
