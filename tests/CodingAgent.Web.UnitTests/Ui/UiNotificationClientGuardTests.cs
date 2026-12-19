using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

public class UiNotificationClientGuardTests
{
    private sealed class NoToken : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class ShouldNotSend : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No request expected.");
    }

    private static UiNotificationClient Client(HttpClient http) => new(http, new NoToken());

    [Fact]
    public async Task SaveTemplatesAsync_WithNullTemplates_ThrowsArgumentNullException()
    {
        using var http = new HttpClient(new ShouldNotSend());
        var client = Client(http);

        await FluentActions.Awaiting(() => client.SaveTemplatesAsync(null!)).Should().ThrowAsync<ArgumentNullException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendGlobalTestAsync_WithBlankDestinationName_ThrowsArgumentException(string? destinationName)
    {
        using var http = new HttpClient(new ShouldNotSend());
        var client = Client(http);

        await FluentActions.Awaiting(() => client.SendGlobalTestAsync(destinationName!)).Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetProjectStatusAsync_WithBlankProjectId_ThrowsArgumentException(string? projectId)
    {
        using var http = new HttpClient(new ShouldNotSend());
        var client = Client(http);

        await FluentActions.Awaiting(() => client.GetProjectStatusAsync(projectId!)).Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendProjectTestAsync_WithBlankProjectId_ThrowsArgumentException(string? projectId)
    {
        using var http = new HttpClient(new ShouldNotSend());
        var client = Client(http);

        await FluentActions.Awaiting(() => client.SendProjectTestAsync(projectId!, new NotificationDestination()))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SendProjectTestAsync_WithNullDraft_ThrowsArgumentNullException()
    {
        using var http = new HttpClient(new ShouldNotSend());
        var client = Client(http);

        await FluentActions.Awaiting(() => client.SendProjectTestAsync("project-id", null!))
            .Should().ThrowAsync<ArgumentNullException>();
    }
}
