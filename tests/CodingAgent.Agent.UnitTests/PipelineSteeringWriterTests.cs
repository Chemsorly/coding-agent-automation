using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="PipelineSteeringWriter"/>. Writing is tested through <c>WriteSteeringStep</c> and the
/// consolidation executors; here empty texts and the report of a run that uses the default directories, which
/// writes nothing.
/// </summary>
public class PipelineSteeringWriterTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("", null)]
    [InlineData(null, "")]
    public void Write_KiroCliWithEmptyTexts_CreatesNoKiroFolder(string? projectContent, string? repoContent)
    {
        var workspace = Directory.CreateTempSubdirectory("kiro-steering-").FullName;
        try
        {
            var written = PipelineSteeringWriter.Write(
                AgentProviderType.KiroCli, workspace, projectContent, repoContent);

            written.Should().BeEmpty();
            Directory.Exists(Path.Combine(workspace, ".kiro")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Theory]
    [InlineData(AgentProviderType.ClaudeCode)]
    [InlineData(AgentProviderType.OpenCode)]
    public void DescribeWritten_WithoutDirectories_NamesTheDefaultDirectory(AgentProviderType providerType)
    {
        var expected = providerType == AgentProviderType.ClaudeCode
            ? ClaudeSteeringFiles.DefaultRulesDirectory
            : OpenCodeSteeringFiles.DefaultDirectory;

        var line = PipelineSteeringWriter.DescribeWritten(["project"], providerType);

        line.Should().Be($"📋 Wrote pipeline steering (project) to {expected}");
    }
}
