using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Agent.OpenCode;
using Moq;

namespace CodingAgent.Agent.UnitTests;

public class OpenCodeServerStartupServiceTests
{
    [Fact]
    public async Task StartAsync_StartsTheServerWithoutSecrets()
    {
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        var server = new Mock<IOpenCodeServer>();
        server.Setup(s => s.StartAsync(null, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var sut = new OpenCodeServerStartupService(server.Object);

        await sut.StartAsync(token);

        server.Verify(s => s.StartAsync(null, token), Times.Once);
    }

    [Fact]
    public async Task StopAsync_Completes()
    {
        var sut = new OpenCodeServerStartupService(Mock.Of<IOpenCodeServer>());

        var task = sut.StopAsync(CancellationToken.None);
        await task;

        task.IsCompletedSuccessfully.Should().BeTrue();
    }
}
