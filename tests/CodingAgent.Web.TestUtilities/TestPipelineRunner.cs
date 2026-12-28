using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Services.Steps;

namespace CodingAgent.Web.TestUtilities;

/// <summary>
/// Test-only pipeline runner that executes the full step pipeline without requiring
/// <see cref="PipelineOrchestrationService"/>. Constructs a <see cref="PipelineStepContext"/>
/// directly from injected providers and calls <see cref="PipelineStepRunner.ExecuteAsync"/>.
/// </summary>
/// <remarks>
/// This replaces the former internal <c>StartPipelineAsync</c> test entry point.
/// Tests construct this runner with their mocked providers and call <see cref="RunAsync"/>
/// to exercise pipeline step logic end-to-end.
/// </remarks>
public sealed class TestPipelineRunner : IDisposable, IAsyncDisposable
{
    private readonly IConfigurationStore _configStore;
    private readonly IProviderFactory _providerFactory;
    private readonly IssueDescriptionParser _issueParser;
    private readonly IAgentPhaseExecutor _agentExecution;
    private readonly IQualityGateExecutor _qualityGates;
    private readonly IQualityGateValidator? _qualityGateValidator;
    private readonly IBrainSyncService _brainSync;
    private readonly PullRequestOrchestrator _prOrchestrator;
    private readonly IPipelineRunHistoryService _historyService;
    private readonly Serilog.ILogger _logger;

    private readonly PipelineRunLifecycleService _lifecycle;

    /// <summary>Provider manager for the active run â€” stored for cancel-time label swap.</summary>
    private PipelineProviderManager? _activeProviderManager;

    /// <summary>The currently active run, or null if idle.</summary>
    public PipelineRun? ActiveRun => _lifecycle.ActiveRun;

    /// <summary>Whether a pipeline run is currently in progress.</summary>
    public bool IsRunning => _lifecycle.IsRunning;

    /// <summary>Fired after each state transition.</summary>
    public event Action? OnChange
    {
        add => _lifecycle.OnChange += value;
        remove => _lifecycle.OnChange -= value;
    }

    /// <summary>Fired for each agent output line.</summary>
    public event Action<string>? OnOutputLine
    {
        add => _lifecycle.OnOutputLine += value;
        remove => _lifecycle.OnOutputLine -= value;
    }

    /// <summary>Returns run history (async).</summary>
    public Task<IReadOnlyList<PipelineRunSummary>> GetRunHistoryAsync(CancellationToken ct = default)
        => _historyService.GetRunHistoryAsync(ct);

    public TestPipelineRunner(
        IConfigurationStore configStore,
        IProviderFactory providerFactory,
        IssueDescriptionParser issueParser,
        IAgentPhaseExecutor agentExecution,
        IQualityGateExecutor qualityGates,
        Serilog.ILogger logger,
        IBrainUpdateService? brainUpdateService = null,
        IPipelineRunHistoryService? historyService = null,
        IQualityGateValidator? qualityGateValidator = null,
        PullRequestOrchestrator? prOrchestrator = null)
    {
        _configStore = configStore;
        _providerFactory = providerFactory;
        _issueParser = issueParser;
        _agentExecution = agentExecution;
        _qualityGates = qualityGates;
        _qualityGateValidator = qualityGateValidator;
        _logger = logger;
        _prOrchestrator = prOrchestrator ?? new PullRequestOrchestrator(logger);
        _brainSync = new BrainSyncService(
            brainUpdateService ?? new NullBrainUpdateService(), logger);
        _historyService = historyService ?? new InMemoryPipelineRunHistoryService();
        _lifecycle = new PipelineRunLifecycleService(_historyService, null, logger);
    }

    /// <summary>
    /// Executes the full pipeline step sequence. Drop-in replacement for the former
    /// <c>PipelineOrchestrationService.StartPipelineAsync</c> test entry point.
    /// </summary>
    public async Task<PipelineRun> RunAsync(
        string issueProviderId, string repoProviderId, string issueIdentifier,
        string agentProviderId, CancellationToken ct,
        string? brainProviderId = null, string? pipelineProviderId = null)
    {
        _lifecycle.CreateLinkedCancellationToken(ct);
        var linkedCt = _lifecycle.CancellationTokenSource!.Token;

        var config = await _configStore.LoadPipelineConfigAsync(linkedCt);

        // Resolve provider configs
        var providerManager = new PipelineProviderManager(_configStore, _providerFactory, _logger);
        _activeProviderManager = providerManager;
        var issueProviderConfig = await providerManager.ResolveProviderConfigAsync(
            issueProviderId, ProviderKind.Issue, linkedCt);
        var repoProviderConfig = await providerManager.ResolveProviderConfigAsync(
            repoProviderId, ProviderKind.Repository, linkedCt);
        var agentProviderConfig = await providerManager.ResolveProviderConfigAsync(
            agentProviderId, ProviderKind.Agent, linkedCt);

        config = PipelineConfigurationResolver.ApplyBlacklistOverride(config, repoProviderConfig);

        await providerManager.CreateCoreProvidersAsync(
            issueProviderConfig, repoProviderConfig, agentProviderConfig, linkedCt);
        var issueProvider = providerManager.ActiveIssueProvider!;

        if (!string.IsNullOrEmpty(brainProviderId))
            await providerManager.CreateBrainProviderAsync(brainProviderId, linkedCt);

        var configuredModel = agentProviderConfig.Settings.GetValueOrDefault(
            ProviderSettingKeys.Model, "auto");

        var run = PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = issueIdentifier,
            IssueTitle = string.Empty,
            IssueProviderConfigId = issueProviderId,
            RepoProviderConfigId = repoProviderId,
            InitiatedBy = "test",
            AgentProviderConfigId = agentProviderId,
            BrainProviderConfigId = providerManager.ActiveBrainProvider != null ? brainProviderId : null
        });
        run.RepositoryName = providerManager.ActiveRepoProvider!.RepositoryFullName;
        run.ModelName = configuredModel;
        _lifecycle.ActiveRun = run;

        var pipelineConfigId = await providerManager.CreatePipelineProviderAsync(pipelineProviderId, linkedCt);
        if (pipelineConfigId is not null)
            run.PipelineProviderConfigId = pipelineConfigId;

        try
        {
            await providerManager.ValidateProvidersAsync(repoProviderConfig, agentProviderConfig, linkedCt);
            _lifecycle.NotifyChange();

            try
            {
                var labelsOk = await issueProvider.InitializeAsync(AgentLabels.All, linkedCt);
                if (!labelsOk)
                    _logger.Warning("Pipeline {RunId} issue provider label creation partially failed", run.RunId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"Issue provider initialization failed: {ex.Message}", ex);
            }

            await ExecuteStepsAsync(run, issueProvider, providerManager, config, linkedCt);
        }
        catch (Exception ex) when (ex is not InvalidOperationException || ActiveRun != null)
        {
            if (ActiveRun != null && ActiveRun.CurrentStep != PipelineStep.Failed
                && ActiveRun.CurrentStep != PipelineStep.Cancelled)
            {
                run.FailureReason = ex.Message;
                run.CompletedAt = DateTime.UtcNow;
                run.CompletedAtOffset = DateTimeOffset.UtcNow;
                _lifecycle.EmitOutputLine($"âŒ Pipeline failed: {ex.Message}");
                _lifecycle.TransitionTo(run, PipelineStep.Failed);
                // Fire-and-forget: called in catch block where ct may already be cancelled; history must always be saved
                await _lifecycle.AddRunToHistoryAsync(run, CancellationToken.None);
            }
            throw;
        }

        return run;
    }

    /// <summary>Cancels the active run.</summary>
    public async Task CancelPipelineAsync()
    {
        // Match production: swap label to agent:state:cancelled BEFORE lifecycle cancellation
        var run = ActiveRun;
        if (run != null && _activeProviderManager?.ActiveIssueProvider != null)
        {
            try
            {
                await AgentLabelOperations.SwapAsync(
                    (lbl, c) => _activeProviderManager.ActiveIssueProvider!.RemoveLabelAsync(run.IssueIdentifier, lbl, c),
                    (lbl, c) => _activeProviderManager.ActiveIssueProvider!.AddLabelAsync(run.IssueIdentifier, lbl, c),
                    AgentLabels.Cancelled, CancellationToken.None);
            }
            catch { /* match production: swallow label failures */ }
        }
        await _lifecycle.CancelPipelineAsync();
    }

    private async Task ExecuteStepsAsync(
        PipelineRun run,
        IIssueProvider issueProvider,
        PipelineProviderManager providerManager,
        PipelineConfiguration config,
        CancellationToken ct)
    {
        IAgentIssueOperations issueOps = new IssueProviderAdapter(issueProvider, _logger);
        PipelineStepContext? ctx = null;

        var callbacks = new TestCallbacks(_lifecycle, run, providerManager, _prOrchestrator, _brainSync, () => ctx);
        ctx = PipelineStepContext.ForOrchestrator(
            services: new PipelineStepContextServices
            {
                Run = run,
                Config = config,
                RepoProvider = providerManager.ActiveRepoProvider!,
                AgentProvider = providerManager.ActiveAgentProvider!,
                BrainProvider = providerManager.ActiveBrainProvider,
                PipelineProvider = providerManager.ActivePipelineProvider,
                Cts = _lifecycle.CancellationTokenSource,
                ConfigStore = _configStore,
                Callbacks = callbacks,
                IssueOps = issueOps,
                AgentExecution = _agentExecution,
                QualityGates = _qualityGates,
                BrainSync = _brainSync,
                PrOrchestrator = _prOrchestrator,
                Logger = _logger,
                QualityGateValidator = _qualityGateValidator
            },
            issueProvider: issueProvider);
        // An agent gets the reviewers the API resolved when it claimed the work (spec 053 DD7). This runner has no API,
        // so it resolves the configured reviewers itself, as for a repository without stack labels.
        ctx.PreResolvedReviewerConfigs = new ReviewerResolver().Resolve(await _configStore.LoadReviewerConfigsAsync(ct), []);

        var steps = BuildStepPipeline();

        var outcome = await PipelineRunExecutionHost.ExecuteStepsAsync(steps, ctx, ct);

        switch (outcome)
        {
            case PipelineExecutionOutcome.CancelledOutcome when run.CurrentStep is not (PipelineStep.Cancelled or PipelineStep.Failed):
                run.CompletedAt = DateTime.UtcNow;
                run.CompletedAtOffset = DateTimeOffset.UtcNow;
                run.FinalLabel = AgentLabels.Cancelled;
                await callbacks.SwapAgentLabel(run.IssueIdentifier, AgentLabels.Cancelled, CancellationToken.None);
                _lifecycle.EmitOutputLine("🚫 Pipeline cancelled");
                _lifecycle.TransitionTo(run, PipelineStep.Cancelled);
                // Fire-and-forget: called in cancellation path where ct is already cancelled; history must always be saved
                await _lifecycle.AddRunToHistoryAsync(run, CancellationToken.None);
                break;

            case PipelineExecutionOutcome.CancelledOutcome:
                // Already cancelled/failed — no additional transitions needed
                break;

            case PipelineExecutionOutcome.FailedOutcome { Exception: var ex }:
                // Preserve existing behavior: generic exceptions propagate to RunAsync's outer catch
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                break;

            case PipelineExecutionOutcome.CompletedOutcome:
                // Steps completed normally — no action needed at this level
                break;
        }
    }

    private IReadOnlyList<IPipelineStep> BuildStepPipeline()
    {
        var steps = new List<IPipelineStep>
        {
            new FetchIssueStep(_issueParser, new IssueImageExtractor()),
            new CloneRepositoryStep(),
            new OrchestratorEnvironmentSetupStep(),
            new SyncBrainPreRunStep(),
        };
        steps.AddRange(PipelineStepFactory.CreateCoreImplementationSteps());
        return steps;
    }

    public void Dispose()
    {
        _lifecycle.Dispose();
        GC.SuppressFinalize(this);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Test-only IPipelineCallbacks implementation that delegates lifecycle operations
    /// to <see cref="PipelineRunLifecycleService"/> and provider operations to the
    /// mocked providers via <see cref="PipelineProviderManager"/>.
    /// </summary>
    private sealed class TestCallbacks(
        PipelineRunLifecycleService lifecycle,
        PipelineRun run,
        PipelineProviderManager providerManager,
        PullRequestOrchestrator prOrchestrator,
        IBrainSyncService brainSync,
        Func<PipelineStepContext?> ctxAccessor) : IPipelineCallbacks
    {
        public void TransitionTo(PipelineStep step) => lifecycle.TransitionTo(run, step);
        public void EmitOutputLine(string line) => lifecycle.EmitOutputLine(line);
        public void NotifyChange() => lifecycle.NotifyChange();
        public Task AddRunToHistoryAsync(PipelineRun run) => lifecycle.AddRunToHistoryAsync(run, CancellationToken.None);

        public Task UpdateFileChangeStats(PipelineRun run)
            => prOrchestrator.UpdateFileChangeStatsAsync(run, providerManager.ActiveRepoProvider!);

        public async Task SwapAgentLabel(IssueIdentifier issueIdentifier, string label, CancellationToken ct)
        {
            try
            {
                await AgentLabelOperations.SwapAsync(
                    (lbl, c) => providerManager.ActiveIssueProvider!.RemoveLabelAsync(issueIdentifier, lbl, c),
                    (lbl, c) => providerManager.ActiveIssueProvider!.AddLabelAsync(issueIdentifier, lbl, c),
                    label, ct);
            }
            catch { /* match production: swallow label failures */ }
        }

        public async Task RemoveAllAgentLabels(IssueIdentifier issueIdentifier, CancellationToken ct)
        {
            try
            {
                await AgentLabelOperations.RemoveAllAsync(
                    (lbl, c) => providerManager.ActiveIssueProvider!.RemoveLabelAsync(issueIdentifier, lbl, c),
                    ct);
            }
            catch { /* match production: swallow label failures */ }
        }

        public async Task CreatePullRequest(PipelineRun run, bool isDraft, CancellationToken ct)
        {
            lifecycle.TransitionTo(run, PipelineStep.FinalizingPullRequest);
            try
            {
                // Set PR info from linked PR before calling the orchestrator (rework mode)
                if (run.LinkedPullRequest != null)
                {
                    run.PullRequestUrl = run.LinkedPullRequest.Url;
                    run.PullRequestNumber = run.LinkedPullRequest.Number.ToString();
                }

                var prUrl = await prOrchestrator.CreatePullRequestAsync(
                    new PullRequestPublishRequest
                    {
                        Run = run,
                        IsDraft = isDraft,
                        RepoProvider = providerManager.ActiveRepoProvider!,
                        Issue = ctxAccessor()?.Issue,
                        IssueComments = ctxAccessor()?.IssueComments,
                        Config = ctxAccessor()?.Config ?? new PipelineConfiguration(),
                        OnOutputLine = line => lifecycle.EmitOutputLine(line),
                        IssueReference = providerManager.ActiveIssueProvider?.FormatIssueReference(run.IssueIdentifier)
                    },
                    isRework: run.LinkedPullRequest != null,
                    ct: ct);

                if (prUrl == null)
                {
                    run.FailureReason = "Agent did not produce any changes. No commits ahead of base branch.";
                    run.CompletedAt = DateTime.UtcNow;
                    run.CompletedAtOffset = DateTimeOffset.UtcNow;
                    run.FinalLabel = AgentLabels.Error;
                    await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Error, ct);
                    lifecycle.EmitOutputLine($"âŒ Pipeline failed: {run.FailureReason}");
                    lifecycle.TransitionTo(run, PipelineStep.Failed);
                    await lifecycle.AddRunToHistoryAsync(run, ct);
                    return;
                }

                run.PullRequestUrl = prUrl;
                await PostPullRequestCompletion(run, isDraft, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run.FailureReason = $"PR creation failed: {ex.Message}";
                run.CompletedAt = DateTime.UtcNow;
                run.CompletedAtOffset = DateTimeOffset.UtcNow;
                run.FinalLabel = AgentLabels.Error;
                await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Error, ct);
                lifecycle.EmitOutputLine($"âŒ Pipeline failed: {run.FailureReason}");
                lifecycle.TransitionTo(run, PipelineStep.Failed);
                await lifecycle.AddRunToHistoryAsync(run, ct);
            }
        }

        public Task CreateDraftPrIfNotExists(PipelineRun run, CancellationToken ct)
            => Task.CompletedTask;

        public async Task FinalizePullRequest(PipelineRun run, bool isDraft, CancellationToken ct)
        {
            lifecycle.TransitionTo(run, PipelineStep.FinalizingPullRequest);
            try
            {
                // If no draft PR was created, fall back to the original CreatePullRequest flow
                if (string.IsNullOrEmpty(run.PullRequestNumber))
                {
                    await CreatePullRequest(run, isDraft, ct);
                    return;
                }

                var prUrl = await prOrchestrator.FinalizePullRequestAsync(
                    new PullRequestPublishRequest
                    {
                        Run = run,
                        IsDraft = isDraft,
                        RepoProvider = providerManager.ActiveRepoProvider!,
                        Issue = ctxAccessor()?.Issue,
                        IssueComments = ctxAccessor()?.IssueComments,
                        Config = ctxAccessor()?.Config ?? new PipelineConfiguration(),
                        OnOutputLine = line => lifecycle.EmitOutputLine(line),
                        IssueReference = providerManager.ActiveIssueProvider?.FormatIssueReference(run.IssueIdentifier)
                    },
                    ct);

                if (prUrl == null && run.PullRequestUrl == null)
                {
                    run.FailureReason = "Agent did not produce any changes. No commits ahead of base branch.";
                    run.CompletedAt = DateTime.UtcNow;
                    run.CompletedAtOffset = DateTimeOffset.UtcNow;
                    run.FinalLabel = AgentLabels.Error;
                    await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Error, ct);
                    lifecycle.EmitOutputLine($"âŒ Pipeline failed: {run.FailureReason}");
                    lifecycle.TransitionTo(run, PipelineStep.Failed);
                    await lifecycle.AddRunToHistoryAsync(run, ct);
                    return;
                }

                if (prUrl != null)
                    run.PullRequestUrl = prUrl;

                await PostPullRequestCompletion(run, isDraft, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run.FailureReason = $"PR finalization failed: {ex.Message}";
                run.CompletedAt = DateTime.UtcNow;
                run.CompletedAtOffset = DateTimeOffset.UtcNow;
                run.FinalLabel = AgentLabels.Error;
                await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Error, ct);
                lifecycle.EmitOutputLine($"âŒ Pipeline failed: {run.FailureReason}");
                lifecycle.TransitionTo(run, PipelineStep.Failed);
                await lifecycle.AddRunToHistoryAsync(run, ct);
            }
        }

        private async Task PostPullRequestCompletion(PipelineRun run, bool isDraft, CancellationToken ct)
        {
            var finalStep = isDraft ? PipelineStep.Failed : PipelineStep.Completed;
            if (isDraft)
            {
                run.FailureReason ??= "Quality gates failed after max retries; draft PR created.";
                run.IsDraftPr = true;
                run.FinalLabel = AgentLabels.Error;
                await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Error, ct);
            }
            else
            {
                run.FinalLabel = AgentLabels.Done;
                await SwapAgentLabel(run.IssueIdentifier, AgentLabels.Done, ct);
            }

            // Brain reflection + post-run sync (if brain provider configured and not read-only)
            var config = ctxAccessor()?.Config;
            if (!isDraft && providerManager.ActiveBrainProvider != null && config?.BrainReadOnly != true)
            {
                lifecycle.TransitionTo(run, PipelineStep.ReflectingOnRun);
                try
                {
                    var agentProvider = providerManager.ActiveAgentProvider;
                    if (agentProvider != null)
                    {
                        var evidenceMd = CodingAgent.Pipeline.Brain.BrainInboxComposer.RenderEvidence(run.BrainEvidence ?? new());
                        var reflectionPrompt = PromptBuilder.BuildReflectionPrompt(run, evidenceMd, run.StackLabels, DateOnly.FromDateTime(DateTime.UtcNow), run.IssueTitle);
                        await agentProvider.ExecuteAsync(
                            new AgentRequest { Prompt = reflectionPrompt, WorkspacePath = run.WorkspacePath ?? "", UseResume = true },
                            ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { /* non-fatal â€” match production behavior */ }

                lifecycle.TransitionTo(run, PipelineStep.SyncingBrainRepoPostRun);
                try
                {
                    var relativePath = run.BrainInboxFile ?? CodingAgent.Pipeline.Brain.BrainLayout.InboxFileName(DateOnly.FromDateTime(DateTime.UtcNow), run.RunId);
                    var header = new CodingAgent.Pipeline.Brain.BrainInboxHeader(
                        RunId: run.RunId, RunType: run.RunType.ToString().ToLowerInvariant(),
                        Outcome: "succeeded", RepositoryFullName: run.RepositoryName ?? "",
                        ProjectName: run.ProjectName, StackLabels: run.StackLabels,
                        Issue: $"#{run.IssueIdentifier}", PullRequestUrl: run.PullRequestUrl,
                        SkillsCommit: null, SkillsFiles: []);
                    var composition = CodingAgent.Pipeline.Brain.BrainInboxComposer.Compose(
                        header, null, run.BrainEvidence ?? new(), null, new Dictionary<string, string>());
                    await brainSync.WriteInboxAsync(run, providerManager.ActiveBrainProvider, relativePath, composition.Text, ct,
                        config?.BrainPushMaxRetries ?? 3);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    run.BrainUpdatesPushed = false;
                }
            }

            run.CompletedAt ??= DateTime.UtcNow;
            run.CompletedAtOffset ??= DateTimeOffset.UtcNow;

            lifecycle.TransitionTo(run, finalStep);
            await lifecycle.AddRunToHistoryAsync(run, ct);

            var duration = (run.CompletedAt ?? DateTimeOffset.UtcNow) - run.StartedAt;
            if (finalStep == PipelineStep.Completed)
            {
                lifecycle.EmitOutputLine($"✅ Pipeline completed in {(int)duration.TotalMinutes}m {duration.Seconds}s");
            }
            else
                lifecycle.EmitOutputLine($"âŒ Pipeline failed: {run.FailureReason}");
        }

        public Task ReportBrainSyncResult(bool contextLoaded, int knowledgeFileCount)
        {
            run.BrainContextLoaded = contextLoaded;
            run.BrainKnowledgeFileCount = knowledgeFileCount;
            lifecycle.NotifyChange();
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Test-local adapter that wraps <see cref="IIssueProvider"/> as <see cref="IAgentIssueOperations"/>.
    /// Mirrors the logic of the deleted production class IssueProviderIssueOperations.
    /// </summary>
    private sealed class IssueProviderAdapter(IIssueProvider issueProvider, Serilog.ILogger logger)
        : IAgentIssueOperations
    {
        public Task<string?> PostCommentAsync(IssueIdentifier issueIdentifier, string body, CancellationToken ct)
            => issueProvider.PostCommentAsync(issueIdentifier, body, ct);

        public async Task SwapLabelAsync(IssueIdentifier issueIdentifier, string newLabel, CancellationToken ct)
        {
            try
            {
                await AgentLabelOperations.SwapAsync(
                    (label, c) => issueProvider.RemoveLabelAsync(issueIdentifier, label, c),
                    (label, c) => issueProvider.AddLabelAsync(issueIdentifier, label, c),
                    newLabel,
                    ct,
                    new LabelSwapOptions
                    {
                        Identifier = issueIdentifier.Value
                    });
            }
            catch (Exception ex)
            {
                logger.Warning(ex, "Failed to swap agent label to {Label} on issue {Issue}", newLabel, issueIdentifier);
            }
        }
    }

    /// <summary>No-op brain update service for tests that don't need brain functionality.</summary>
    private sealed class NullBrainUpdateService : IBrainUpdateService
    {
        public Task<IReadOnlyList<string>> DetectChangesAsync(string brainPath, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public BrainValidationResult Validate(string brainPath, RunId runId, IReadOnlyList<string> changedFiles)
            => new() { SessionLogCreated = true, OperationLogUpdated = true, EntryFormatValid = true };
        public Task AppendFallbackLogEntryAsync(string brainPath, RunId runId, IReadOnlyList<string> modifiedFiles, CancellationToken ct)
            => Task.CompletedTask;
        public Task<BrainSyncResult> CommitAndPushAsync(string brainPath, RunId runId, string issueIdentifier, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3)
            => Task.FromResult(new BrainSyncResult());
        public Task<BrainSyncResult> WriteInboxFileAsync(string relativePath, string text, string message, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3)
            => Task.FromResult(new BrainSyncResult { Success = true, FilesCommitted = 1 });
        public Task<int> PushConsolidationAsync(string brainPath, string commitMessage, IRepositoryProvider brainProvider, CancellationToken ct, int maxPushRetries = 3)
            => Task.FromResult(1);
        public Task<IReadOnlyList<string>> ListTrackedFilesAsync(string brainPath, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public string? ReadFileAtCommit(string brainPath, string commitSha, string relativePath) => null;
        public string? ReadFileAtHead(string brainPath, string relativePath) => null;
        public string GetReviewPatch(string brainPath) => string.Empty;
        public IReadOnlyList<BrainCommitInfo> GetSkillCommitsSinceLastReview(string brainPath) => [];
        public string GetHeadCommitSha(string brainPath) => string.Empty;
        public IReadOnlyList<BrainPathChange> GetWorkingTreeChanges(string brainPath, string baseCommitSha) => [];
        public IReadOnlyDictionary<string, string?> ReadFilesAtCommit(string brainPath, string commitSha) => new Dictionary<string, string?>();
        public void ResetBranchToCommit(string brainPath, string branch, string baseCommitSha) { }
    }
}
