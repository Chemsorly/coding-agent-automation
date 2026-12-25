using AwesomeAssertions;
using CodingAgent.Infrastructure.GitLab;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Unit tests for <see cref="GitLabValidationService"/>.
/// Uses WireMock to simulate GitLab API responses at the HTTP level.
/// NGitLab appends /api/v4 to the base URL, so stubs use that path prefix.
/// </summary>
public class GitLabValidationServiceTests : IAsyncDisposable
{
    private readonly WireMockServer _server;
    private readonly GitLabValidationService _sut = new();

    public GitLabValidationServiceTests()
    {
        _server = WireMockServer.Start();
    }

    public ValueTask DisposeAsync()
    {
        _server.Stop();
        _server.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    private string BaseUrl => _server.Url!;

    private void StubProject(int projectId, int statusCode, object? body = null)
    {
        var response = Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", "application/json");

        if (body is not null)
            response.WithBody(System.Text.Json.JsonSerializer.Serialize(body));

        _server.Given(Request.Create().WithPath($"/api/v4/projects/{projectId}").UsingGet())
            .RespondWith(response);
    }

    #region Rights (spec 062)

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/api/v4")]
    public async Task ScopesAsync_AsksForTheTokenItself(string suffix)
    {
        _server.Given(Request.Create().WithPath("/api/v4/personal_access_tokens/self").WithHeader("PRIVATE-TOKEN", "token").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"id":1,"name":"t","scopes":["read_api","write_repository"]}"""));

        (await _sut.ScopesAsync(BaseUrl + suffix, "token", CancellationToken.None)).Should().Equal("read_api", "write_repository");
    }

    [Theory]
    [InlineData(404, "{}")]
    [InlineData(302, "")]
    [InlineData(200, "<html>sign in</html>")]
    [InlineData(200, "[]")]
    [InlineData(200, "{\"id\":1}")]
    public async Task ScopesAsync_AServerThatDoesNotTell_IsNull(int status, string body)
    {
        _server.Given(Request.Create().WithPath("/api/v4/personal_access_tokens/self").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Location", BaseUrl + "/elsewhere").WithBody(body));

        (await _sut.ScopesAsync(BaseUrl, "token", CancellationToken.None)).Should().BeNull();
        _server.LogEntries.Should().ContainSingle("the token must not follow a redirect");
    }

    /// <summary>An error of the server says nothing about the token, so it must not pass as a server that does not know the route.</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task ScopesAsync_AServerThatRefusesOrFails_Throws(int status)
    {
        _server.Given(Request.Create().WithPath("/api/v4/personal_access_tokens/self").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status));

        var act = () => _sut.ScopesAsync(BaseUrl, "token", CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).WithMessage($"GitLab answered {status} when asked for the scopes of the token.");
    }

    /// <summary>GitLab 19.7 names no role in the project's own answer when the user's group was invited to it.</summary>
    [Theory]
    [InlineData(200, 30)]
    [InlineData(404, null)]
    [InlineData(403, null)]
    public async Task ValidateAsync_WithoutARoleInTheProjectsAnswer_AsksForTheMembership(int status, int? expected)
    {
        StubProject(42, 200, new { id = 42, path_with_namespace = "acme/api", permissions = new { project_access = (object?)null, group_access = (object?)null } });
        _server.Given(Request.Create().WithPath("/api/v4/user").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"id":7,"username":"dana"}"""));
        _server.Given(Request.Create().WithPath("/api/v4/projects/42/members/all/7").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Content-Type", "application/json")
                .WithBody(status == 200 ? """{"id":7,"username":"dana","access_level":30}""" : """{"message":"no"}"""));

        var result = await _sut.ValidateAsync(BaseUrl, "token", "42", CancellationToken.None);

        (result.Success, result.Level, result.AccessLevel).Should().Be((true, expected, expected is null ? "Unknown" : "Developer"));
    }

    [Theory]
    [InlineData(30, null, 30)]
    [InlineData(20, 40, 40)]
    [InlineData(null, 30, 30)]
    [InlineData(null, null, null)]
    public async Task ValidateAsync_ReturnsTheHigherLevelAsANumber(int? projectLevel, int? groupLevel, int? expected)
    {
        StubProject(42, 200, new
        {
            id = 42,
            path_with_namespace = "acme/api",
            permissions = new
            {
                project_access = projectLevel is null ? null : new { access_level = projectLevel },
                group_access = groupLevel is null ? null : new { access_level = groupLevel },
            },
        });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "42", CancellationToken.None);

        (result.Success, result.Level).Should().Be((true, expected));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanPushAsync_ReturnsWhatTheBranchSays(bool canPush)
    {
        _server.Given(Request.Create().WithPath("/api/v4/projects/42/repository/branches/release%2F1").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody(System.Text.Json.JsonSerializer.Serialize(new { name = "release/1", can_push = canPush })));
        _server.Given(Request.Create().WithPath("/api/v4/projects/42/repository/branches/release/1").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody(System.Text.Json.JsonSerializer.Serialize(new { name = "release/1", can_push = canPush })));

        (await _sut.CanPushAsync(BaseUrl, "token", "42", "release/1", CancellationToken.None)).Should().Be(canPush);
    }

    [Fact]
    public async Task CanPushAsync_ABranchThatDoesNotExist_IsNull()
    {
        _server.Given(Request.Create().UsingGet())
            .RespondWith(Response.Create().WithStatusCode(404).WithHeader("Content-Type", "application/json")
                .WithBody("{\"message\":\"404 Branch Not Found\"}"));

        (await _sut.CanPushAsync(BaseUrl, "token", "42", "main", CancellationToken.None)).Should().BeNull();
    }

    #endregion

    #region Input validation (no HTTP calls)

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateAsync_NullOrEmptyApiUrl_ReturnsFailure(string? apiUrl)
    {
        var result = await _sut.ValidateAsync(apiUrl!, "token", "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("API URL is required");
    }

    [Theory]
    [InlineData("ftp://gitlab.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("not-a-url")]
    public async Task ValidateAsync_InvalidUrlScheme_ReturnsFailure(string apiUrl)
    {
        var result = await _sut.ValidateAsync(apiUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("https:// or http://");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateAsync_NullOrEmptyToken_ReturnsFailure(string? token)
    {
        var result = await _sut.ValidateAsync("https://gitlab.com", token!, "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Access token is required");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ValidateAsync_NullOrEmptyProjectId_ReturnsFailure(string? projectId)
    {
        var result = await _sut.ValidateAsync("https://gitlab.com", "token", projectId!, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Project ID is required");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("12.5")]
    [InlineData("not-a-number")]
    public async Task ValidateAsync_NonNumericProjectId_ReturnsFailure(string projectId)
    {
        var result = await _sut.ValidateAsync("https://gitlab.com", "token", projectId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Invalid project ID");
    }

    #endregion

    #region HTTP error paths

    [Fact]
    public async Task ValidateAsync_401Response_ReturnsInvalidTokenMessage()
    {
        StubProject(123, 401, new { message = "401 Unauthorized" });

        var result = await _sut.ValidateAsync(BaseUrl, "bad-token", "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Invalid access token");
    }

    [Fact]
    public async Task ValidateAsync_404Response_ReturnsProjectNotFoundMessage()
    {
        StubProject(999, 404, new { message = "404 Project Not Found" });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "999", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task ValidateAsync_403Response_ReturnsAccessDeniedMessage()
    {
        StubProject(123, 403, new { message = "403 Forbidden" });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Access denied");
    }

    [Fact]
    public async Task ValidateAsync_ConnectivityError_ReturnsFailureMessage()
    {
        // Point at a URL that will refuse connections
        var result = await _sut.ValidateAsync(
            "http://127.0.0.1:1", "token", "123", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    #endregion

    #region Success path

    [Fact]
    public async Task ValidateAsync_SuccessResponse_ReturnsProjectPathAndAccessLevel()
    {
        StubProject(123, 200, new
        {
            id = 123,
            path_with_namespace = "my-group/my-project",
            http_url_to_repo = "https://gitlab.com/my-group/my-project.git",
            permissions = new
            {
                project_access = new { access_level = 40 },
                group_access = (object?)null
            }
        });

        var result = await _sut.ValidateAsync(BaseUrl, "valid-token", "123", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.ProjectPath.Should().Be("my-group/my-project");
        result.AccessLevel.Should().Be("Maintainer");
        result.ErrorMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(10, "Guest")]
    [InlineData(20, "Reporter")]
    [InlineData(30, "Developer")]
    [InlineData(40, "Maintainer")]
    [InlineData(50, "Owner")]
    public async Task ValidateAsync_MapsAccessLevelCorrectly(int accessLevel, string expected)
    {
        StubProject(123, 200, new
        {
            id = 123,
            path_with_namespace = "group/project",
            http_url_to_repo = "https://gitlab.com/group/project.git",
            permissions = new
            {
                project_access = new { access_level = accessLevel },
                group_access = (object?)null
            }
        });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.AccessLevel.Should().Be(expected);
    }

    [Fact]
    public async Task ValidateAsync_GroupAccessHigherThanProject_UsesGroupAccess()
    {
        StubProject(123, 200, new
        {
            id = 123,
            path_with_namespace = "group/project",
            http_url_to_repo = "https://gitlab.com/group/project.git",
            permissions = new
            {
                project_access = new { access_level = 20 },
                group_access = new { access_level = 40 }
            }
        });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.AccessLevel.Should().Be("Maintainer");
    }

    [Fact]
    public async Task ValidateAsync_OnlyGroupAccess_UsesGroupAccess()
    {
        StubProject(123, 200, new
        {
            id = 123,
            path_with_namespace = "group/project",
            http_url_to_repo = "https://gitlab.com/group/project.git",
            permissions = new
            {
                project_access = (object?)null,
                group_access = new { access_level = 30 }
            }
        });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.AccessLevel.Should().Be("Developer");
    }

    [Fact]
    public async Task ValidateAsync_NoPermissions_ReturnsUnknown()
    {
        StubProject(123, 200, new
        {
            id = 123,
            path_with_namespace = "group/project",
            http_url_to_repo = "https://gitlab.com/group/project.git",
            permissions = new
            {
                project_access = (object?)null,
                group_access = (object?)null
            }
        });

        var result = await _sut.ValidateAsync(BaseUrl, "token", "123", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.AccessLevel.Should().Be("Unknown");
    }

    #endregion
}
