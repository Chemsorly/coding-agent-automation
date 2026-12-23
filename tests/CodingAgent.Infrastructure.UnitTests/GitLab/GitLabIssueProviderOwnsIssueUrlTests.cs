using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Unit tests for <see cref="GitLabIssueProvider.OwnsIssueUrlAsync"/>.
/// Uses WireMock to simulate the GitLab project lookup at the HTTP level, so the tested URLs start with the
/// server's URL. NGitLab appends /api/v4 to the base URL, so the stub uses that path prefix.
/// </summary>
public class GitLabIssueProviderOwnsIssueUrlTests : IAsyncDisposable
{
    private readonly WireMockServer _server;
    private readonly GitLabIssueProvider _sut;

    public GitLabIssueProviderOwnsIssueUrlTests()
    {
        _server = WireMockServer.Start();
        _server.Given(Request.Create().WithPath("/api/v4/projects/123").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = 123,
                    path_with_namespace = "acme/api",
                    http_url_to_repo = "https://gitlab.com/acme/api.git"
                })));
        _sut = new GitLabIssueProvider(_server.Url!, "token", 123);
    }

    public async ValueTask DisposeAsync()
    {
        await _sut.DisposeAsync();
        _server.Stop();
        _server.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("/acme/api/-/issues/7", true)]
    [InlineData("/acme/api/-/work_items/7", true)]
    [InlineData("/ACME/api/-/issues/7", true)]
    [InlineData("/acme/api-internal/-/issues/7", false)]
    [InlineData("/acme/other/-/issues/7", false)]
    public async Task OwnsIssueUrlAsync_ComparesTheProjectPath(string path, bool expected)
    {
        var owns = await _sut.OwnsIssueUrlAsync(_server.Url + path, CancellationToken.None);

        owns.Should().Be(expected);
    }

    [Fact]
    public async Task OwnsIssueUrlAsync_ApiUrlWithTrailingSlash_StillMatches()
    {
        await using var sut = new GitLabIssueProvider(_server.Url + "/", "token", 123);

        var owns = await sut.OwnsIssueUrlAsync($"{_server.Url}/acme/api/-/issues/7", CancellationToken.None);

        owns.Should().BeTrue();
    }

    [Fact]
    public async Task OwnsIssueUrlAsync_OtherHost_IsFalseWithoutAnApiCall()
    {
        var owns = await _sut.OwnsIssueUrlAsync("https://gitlab.com/acme/api/-/issues/7", CancellationToken.None);

        owns.Should().BeFalse();
        _server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task OwnsIssueUrlAsync_LoadsTheProjectOnce()
    {
        var first = await _sut.OwnsIssueUrlAsync($"{_server.Url}/acme/api/-/issues/7", CancellationToken.None);
        var second = await _sut.OwnsIssueUrlAsync($"{_server.Url}/acme/api/-/issues/8", CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        _server.LogEntries.Should().ContainSingle();
    }
}
