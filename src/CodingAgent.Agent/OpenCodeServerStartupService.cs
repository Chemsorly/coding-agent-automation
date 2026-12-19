using CodingAgent.Agent.OpenCode;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Agent;

internal sealed class OpenCodeServerStartupService(IOpenCodeServer server) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.StartAsync(null, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
