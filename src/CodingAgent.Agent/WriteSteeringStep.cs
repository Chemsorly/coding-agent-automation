using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Steps;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent;

/// <summary>
/// Writes pipeline-managed steering files before the agent starts.
/// Branches on agent provider type: Kiro CLI gets .kiro/steering/ files; Claude Code gets user-level
/// rules in ~/.claude/rules/ and OpenCode instruction files in /app/workspaces/.opencode/, both outside the workspace.
/// </summary>
internal sealed class WriteSteeringStep : IPipelineStep
{
    private readonly JobAssignmentMessage _job;
    private readonly ILogger _logger;
    private readonly string _claudeRulesDirectory;
    private readonly string _openCodeDirectory;

    public string StepName => "WriteSteering";

    public WriteSteeringStep(
        JobAssignmentMessage job, ILogger? logger = null, string? claudeRulesDirectory = null, string? openCodeDirectory = null)
    {
        _job = job;
        _logger = logger ?? Log.Logger;
        _claudeRulesDirectory = claudeRulesDirectory ?? ClaudeSteeringFiles.DefaultRulesDirectory;
        _openCodeDirectory = openCodeDirectory ?? OpenCodeSteeringFiles.DefaultDirectory;
    }

    public Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        var providerType = context.AgentProvider.ProviderType;

        // Claude Code and OpenCode steering lives outside the workspace, so stale files from an
        // earlier job are removed even when this job has no steering.
        if (string.IsNullOrEmpty(_job.ProjectSteeringContent) && string.IsNullOrEmpty(_job.RepoSteeringContent)
            && providerType is not (AgentProviderType.ClaudeCode or AgentProviderType.OpenCode))
        {
            _logger.Debug("Pipeline {RunId} no steering content configured, skipping", context.Run.RunId);
            return Task.FromResult(StepResult.Continue);
        }

        try
        {
            var written = PipelineSteeringWriter.Write(
                providerType, context.Run.WorkspacePath!, _job.ProjectSteeringContent, _job.RepoSteeringContent,
                _claudeRulesDirectory, _openCodeDirectory);
            if (written.Count > 0)
                context.Callbacks.EmitOutputLine(
                    PipelineSteeringWriter.DescribeWritten(written, providerType, _claudeRulesDirectory, _openCodeDirectory));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "Pipeline {RunId} failed to write steering files to workspace, continuing without them",
                context.Run.RunId);
        }

        return Task.FromResult(StepResult.Continue);
    }
}
