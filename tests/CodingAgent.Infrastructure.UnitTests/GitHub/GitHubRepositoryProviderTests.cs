using System.Reflection;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Interfaces;
using Moq;
using Octokit;

namespace CodingAgent.Infrastructure.UnitTests;

public class GitHubRepositoryProviderTests
{
    // --- REQ-2.6: Vestigial static helpers removed ---

    [Theory]
    [InlineData("GenerateBranchName")]
    [InlineData("GeneratePrTitle")]
    [InlineData("GeneratePrBody")]
    [InlineData("GenerateCommitMessage")]
    public void GitHubRepositoryProvider_DoesNotContainStaticWrapperMethod(string methodName)
    {
        var methods = typeof(GitHubRepositoryProvider)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);

        methods.Should().NotContain(m => m.Name == methodName,
            $"GitHubRepositoryProvider should not contain '{methodName}' — it was moved to PipelineFormatting (REQ-2.6)");
    }

    [Fact]
    public void GitHubRepositoryProvider_DoesNotContainNonAlphanumericPattern()
    {
        var fields = typeof(GitHubRepositoryProvider)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);

        fields.Should().NotContain(f => f.Name.Contains("NonAlphanumeric", StringComparison.OrdinalIgnoreCase),
            "GitHubRepositoryProvider should not contain NonAlphanumericPattern — it was a duplicate of PipelineFormatting (REQ-2.6)");
    }

    // --- FormatCloseReference: the issue tracker can be another repository than the code repository (#4985) ---

    [Theory]
    // The same repository keeps the bare form, whatever the casing.
    [InlineData("https://api.github.com", "https://github.com/acme/app/issues/12", "Closes #12")]
    [InlineData("https://api.github.com", "https://github.com/ACME/App/issues/12", "Closes #12")]
    [InlineData("https://ghe.example.com/api/v3", "https://ghe.example.com/acme/app/issues/12", "Closes #12")]
    // Another repository on the same host.
    [InlineData("https://api.github.com", "https://github.com/acme/issues/issues/12", "Closes acme/issues#12")]
    [InlineData("https://api.github.com", "https://github.com/other/app/issues/12", "Closes other/app#12")]
    [InlineData("https://ghe.example.com/api/v3", "https://ghe.example.com/acme/issues/issues/12", "Closes acme/issues#12")]
    // Another host.
    [InlineData("https://api.github.com", "https://gitlab.com/acme/app/-/issues/12",
        "Closes https://gitlab.com/acme/app/-/issues/12")]
    [InlineData("https://api.github.com", "https://ghe.example.com/acme/app/issues/12",
        "Closes https://ghe.example.com/acme/app/issues/12")]
    // Not a URL that names a repository.
    [InlineData("https://api.github.com", "https://github.com/browse/ABC-12", "Closes https://github.com/browse/ABC-12")]
    // No URL.
    [InlineData("https://api.github.com", null, "Closes #12")]
    [InlineData("https://api.github.com", "", "Closes #12")]
    public async Task FormatCloseReference_NamesTheIssueRepositoryWhenItIsNotThisOne(
        string apiUrl, string? issueUrl, string expected)
    {
        await using var github = new GitHubRepositoryProvider(
            new GitHubConnectionInfo(apiUrl, "acme", "app"), "token", "main");
        IRepositoryProvider provider = github;

        var result = provider.FormatCloseReference("12", issueUrl);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task FormatCloseReference_OwnHostUnknown_UsesTheUrlForm()
    {
        // The test constructor keeps no API URL, so no URL can be known to be on this provider's host.
        await using var github = new GitHubRepositoryProvider(
            new GitHubConnectionInfo("https://api.github.com", "acme", "app"),
            new Mock<IGitHubClient>().Object, "token", "main");
        IRepositoryProvider provider = github;

        var result = provider.FormatCloseReference("12", "https://github.com/acme/app/issues/12");

        result.Should().Be("Closes https://github.com/acme/app/issues/12");
    }
}
