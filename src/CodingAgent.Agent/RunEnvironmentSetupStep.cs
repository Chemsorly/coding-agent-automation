using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent;

/// <summary>
/// Pipeline step that executes per-repository environment setup commands (e.g., configuring
/// private NuGet feeds, installing tools) after clone but before the coding agent starts.
/// Merges project-level and repo-level secrets (repo wins on key collision) and stores them
/// in <see cref="PipelineStepContext.InjectedSecrets"/> for per-process injection into the
/// agent subprocess and for pipeline-wide output masking. Also injects into each setup step process.
/// </summary>
internal sealed class RunEnvironmentSetupStep : IPipelineStep
{
    public string StepName => "RunEnvironmentSetup";

    private readonly JobAssignmentMessage _job;
    private readonly ILogger _logger;

    public RunEnvironmentSetupStep(JobAssignmentMessage job, ILogger? logger = null)
    {
        _job = job;
        _logger = logger ?? Log.Logger;
    }

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        var repoConfig = _job.ProviderConfigs.TryGetProviderConfig(_job.RepoProviderConfigId);

        // Merge secrets: project-level as base, repo-level overlays (repo wins on key collision)
        var (effectiveSecrets, supersededKeys) = MergeSecrets(_job.ProjectSecrets, repoConfig?.Secrets);

        var hasSecrets = effectiveSecrets.Count > 0;
        var hasSetupSteps = repoConfig?.SetupSteps is { Count: > 0 };

        // Skip if both secrets and setup steps are empty/null
        if (!hasSecrets && !hasSetupSteps)
            return StepResult.Continue;

        context.Callbacks.TransitionTo(PipelineStep.RunningEnvironmentSetup);

        // Store secrets in context for per-process injection into the agent subprocess
        // and for pipeline-wide output masking. Do NOT set process-wide environment variables.
        if (hasSecrets)
        {
            context.InjectedSecrets = effectiveSecrets;
            (context.IssueOps as OrchestratorProxy)?.SetSecretsToMask(effectiveSecrets);

            var keyList = string.Join(", ", effectiveSecrets.Keys);

            context.Callbacks.EmitOutputLine(
                SecretMasker.Mask($"🔐 Injected {effectiveSecrets.Count} environment secrets (keys: {keyList})", effectiveSecrets));

            if (supersededKeys.Count > 0)
            {
                var supersededList = string.Join(", ", supersededKeys);
                context.Callbacks.EmitOutputLine(
                    $"⚠️ Repo-level secrets superseded project-level for keys: {supersededList}");
            }
        }

        var steps = repoConfig?.SetupSteps ?? [];

        _logger.Information("Pipeline {RunId} executing {StepCount} setup steps", context.Run.RunId, steps.Count);

        foreach (var step in steps)
        {
            _logger.Information("Pipeline {RunId} running setup step '{StepName}': {Command}",
                context.Run.RunId, step.Name, step.Command);
            context.Callbacks.EmitOutputLine(SecretMasker.Mask($"🔧 Running setup: {step.Name}", effectiveSecrets));

            var result = await SetupCommandRunner.RunAsync(
                step.Command, step.Name, context.Run.WorkspacePath!, effectiveSecrets,
                line => context.Callbacks.EmitOutputLine(line), ct);

            if (!result.Success)
            {
                // NOTE: Record telemetry on failure (Activity.Current?.RecordMaskedError / SetStatus) to maintain
                // observability parity with the Pipeline version of RunEnvironmentSetupStep.
                _logger.Error("Pipeline {RunId} setup step '{StepName}' failed: {Message}",
                    context.Run.RunId, step.Name, result.FailureMessage);
                await context.FailRunAsync(result.FailureMessage!, ct);
                return StepResult.Stop;
            }

            _logger.Information("Pipeline {RunId} setup step '{StepName}' completed successfully (exit code 0)",
                context.Run.RunId, step.Name);
        }

        context.Callbacks.EmitOutputLine($"✅ Environment setup complete ({steps.Count} steps)");
        return StepResult.Continue;
    }

    /// <summary>
    /// Merges project-level and repo-level secrets. Repo secrets take precedence on key collision.
    /// </summary>
    internal static (Dictionary<string, string> Merged, List<string> SupersededKeys) MergeSecrets(
        Dictionary<string, string>? projectSecrets,
        Dictionary<string, string>? repoSecrets)
    {
        if (projectSecrets is null or { Count: 0 } && repoSecrets is null or { Count: 0 })
            return (new Dictionary<string, string>(), []);

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        var supersededKeys = new List<string>();

        // Start with project secrets as base
        if (projectSecrets is { Count: > 0 })
        {
            foreach (var (key, value) in projectSecrets)
                merged[key] = value;
        }

        // Overlay repo secrets (repo wins on key collision)
        if (repoSecrets is { Count: > 0 })
        {
            foreach (var (key, value) in repoSecrets)
            {
                if (merged.ContainsKey(key))
                    supersededKeys.Add(key);
                merged[key] = value;
            }
        }

        return (merged, supersededKeys);
    }

}
