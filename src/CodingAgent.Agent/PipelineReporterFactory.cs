using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Default implementation of <see cref="IPipelineReporterFactory"/> that creates
/// <see cref="PipelineSignalRReporter"/> instances with the provided logger.
/// </summary>
public sealed class PipelineReporterFactory : IPipelineReporterFactory
{
    private readonly Serilog.ILogger _logger;

    public PipelineReporterFactory(Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public PipelineSignalRReporter Create(
        HubConnectionSource connection,
        OutputBatcher outputBatcher,
        string jobId,
        PipelineRun run,
        Action<PipelineStep?>? onStepChanged)
    {
        return new PipelineSignalRReporter(connection, outputBatcher, jobId, run, onStepChanged, _logger);
    }
}
