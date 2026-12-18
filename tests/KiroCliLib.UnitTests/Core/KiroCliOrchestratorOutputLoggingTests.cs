using KiroCliLib.Core;
using Moq;
using Serilog;

namespace KiroCliLib.UnitTests.Core;

public class KiroCliOrchestratorOutputLoggingTests
{
    [Fact]
    public async Task StdoutLine_IsLoggedAtDebug_NotAtInformation()
    {
        var process = new Mock<IProcessWrapper>();
        process.Setup(p => p.StartAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>()))
            .Callback(() =>
            {
                process.Raise(p => p.OutputReceived += null, process.Object, "token=s3cr3t-value");
            })
            .ReturnsAsync(0);

        var config = new global::KiroCliLib.Configuration.Configuration();
        var logger = new Mock<ILogger>();
        var orchestrator = new KiroCliOrchestrator(config, logger.Object, () => process.Object);

        await orchestrator.ExecutePromptAsync("p", "/tmp", false, CancellationToken.None);

        logger.Verify(l => l.Information("Kiro: {Line}", It.IsAny<string>()), Times.Never());
        logger.Verify(l => l.Debug("Kiro: {Line}", "token=s3cr3t-value"), Times.Once());
    }
}
