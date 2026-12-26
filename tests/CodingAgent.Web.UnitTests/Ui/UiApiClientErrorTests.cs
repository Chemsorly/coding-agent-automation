using System.Net;
using AwesomeAssertions;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

public class UiApiClientErrorTests
{
    private sealed class NoToken : IUiAccessTokenSource
    {
        public ValueTask<string?> GetTokenAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class Answers(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("internal detail") });
    }

    private static HttpClient Http(HttpStatusCode status) => new(new Answers(status)) { BaseAddress = new Uri("http://localhost") };

    [Fact]
    public async Task AFailedRead_SaysWhichStatusTheApiReturned()
    {
        using var http = Http(HttpStatusCode.InternalServerError);

        var thrown = await FluentActions.Awaiting(() => new UiSettingsClient(http, new NoToken()).GetAgentCapacityAsync())
            .Should().ThrowAsync<HttpRequestException>();

        thrown.Which.Message.Should().Be("The API returned 500.", "the trimmed client has only resource keys for the framework's own text");
        thrown.Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        // A read that answers null for a 404 is a separate path.
        (await FluentActions.Awaiting(() => new UiSettingsClient(http, new NoToken()).GetProjectByIdAsync("p-1")).Should().ThrowAsync<HttpRequestException>())
            .Which.Message.Should().Be("The API returned 500.");
    }

    [Fact]
    public async Task AFailedWriteAndAFailedExport_SayItToo()
    {
        using var http = Http(HttpStatusCode.InternalServerError);
        var client = new UiSettingsClient(http, new NoToken());

        (await FluentActions.Awaiting(() => client.DeleteTemplateAsync("p-1", "t-1")).Should().ThrowAsync<HttpRequestException>())
            .Which.Message.Should().Be("The API returned 500.");
        (await FluentActions.Awaiting(() => client.ExportConfigAsync()).Should().ThrowAsync<HttpRequestException>())
            .Which.Message.Should().Be("The API returned 500.");
    }
}
