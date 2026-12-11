using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

public class ToolCallSummaryTests
{
    [Fact]
    public void FormatArguments_ScalarArguments_KeyValueInGivenOrder()
    {
        using var doc = JsonDocument.Parse("""{"method":"get","owner":"o","repo":"r","issue_number":4477}""");

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().Be("method=get, owner=o, repo=r, issue_number=4477");
    }

    [Fact]
    public void FormatArguments_ObjectsArraysAndNulls_AreLeftOut()
    {
        using var doc = JsonDocument.Parse("""{"labels":["a"],"filter":{"x":1},"since":null,"draft":true}""");

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().Be("draft=true");
    }

    [Fact]
    public void FormatArguments_MultiLineString_KeepsFirstLine()
    {
        using var doc = JsonDocument.Parse("""{"body":"line one\nline two"}""");

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().Be("body=line one");
    }

    [Fact]
    public void FormatArguments_BearerToken_IsRedacted()
    {
        using var doc = JsonDocument.Parse("""{"auth":"Bearer abc123"}""");

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().Be("auth=Bearer ***");
    }

    [Fact]
    public void FormatArguments_LongValue_IsCutTo200()
    {
        using var doc = JsonDocument.Parse($$"""{"q":"{{new string('x', 300)}}"}""");

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().HaveLength(201).And.EndWith("…");
    }

    [Fact]
    public void FormatArguments_SecretStraddlingTheCut_IsNotPartlyShown()
    {
        var json = $$"""{"q":"{{new string('x', 190)}}","ref":"ghp_{{new string('A', 36)}}"}""";

        using var doc = JsonDocument.Parse(json);

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().Be("q=" + new string('x', 190) + ", ref=**…");
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("""{"a":{}}""")]
    public void FormatArguments_NotAnObjectOrNoScalars_ReturnsNull(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var summary = ToolCallSummary.FormatArguments(doc.RootElement);

        summary.Should().BeNull();
    }
}
