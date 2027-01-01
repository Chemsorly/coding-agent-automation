using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Constructs the pipeline execution context (orchestrators, reporter, delegates, and parameter objects)
/// from a <see cref="JobAssignmentMessage"/> and resolved providers. Extracted from
/// <see cref="LocalPipelineExecutor.ExecutePipelineStepsAsync"/> to enable isolated unit testing
/// of context construction without requiring a full pipeline execution.
/// </summary>
internal sealed class PipelineExecutionContextBuilder
{
    private readonly IQualityGateValidator _qualityGateValidator;
    private readonly IPipelineReporterFactory _reporterFactory;
    private readonly IBrainUpdateService? _brainUpdateService;
    private readonly IPipelineRunHistoryService? _historyService;
    private readonly FeedbackService _feedbackService;
    private readonly PullRequestFinalizationService? _finalization;
    private readonly AgentId _agentId;
    private readonly Serilog.ILogger _logger;

    /// <summary>
    /// Test seam: when set, invoked inside the try block after CTS creation to simulate a failure.
    /// Enables unit testing of the catch block's cleanup logic. Null (no-op) in production.
    /// </summary>
    internal Action? _testThrowAfterCtsCreation;

    public PipelineExecutionContextBuilder(PipelineExecutionContextBuilderDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(deps.QualityGateValidator);
        ArgumentNullException.ThrowIfNull(deps.ReporterFactory);
        ArgumentNullException.ThrowIfNull(deps.FeedbackService);
        ArgumentNullException.ThrowIfNull(deps.Logger);

        _qualityGateValidator = deps.QualityGateValidator;
        _reporterFactory = deps.ReporterFactory;
        _feedbackService = deps.FeedbackService;
        _agentId = deps.AgentId;
        _logger = deps.Logger;
        _brainUpdateService = deps.BrainUpdateService;
        _historyService = deps.HistoryService;
        _finalization = deps.Finalization;
    }

    /// <summary>
    /// Constructs all orchestrators, the reporter, delegates, and parameter objects needed
    /// for a single pipeline execution.
    /// </summary>
    public async Task<PipelineExecutionBuildResult> Build(PipelineBuildRequest req)
    {
        var job = req.Job;
        var config = req.Config;
        var repoProvider = req.RepoProvider;
        var agentProvider = req.AgentProvider;
        var brainProvider = req.BrainProvider;
        var pipelineProvider = req.PipelineProvider;
        var issueOps = req.IssueOps;
        var connection = req.Connection;
        var outputBatcher = req.OutputBatcher;
        var onStepChanged = req.OnStepChanged;
        var ct = req.Ct;
        var run = PipelineRun.CreateForRunType(new PipelineRunCreationParams
        {
            RunId = job.JobId,
            IssueIdentifier = job.IssueIdentifier,
            IssueTitle = job.IssueDetail.Title,
            IssueUrl = job.IssueDetail.Url,
            IssueProviderConfigId = string.Empty,
            RepoProviderConfigId = job.RepoProviderConfigId,
            RunType = job.RunType,
            InitiatedBy = job.InitiatedBy,
            AgentId = _agentId.Value,
            BrainProviderConfigId = brainProvider is not null ? job.BrainProviderConfigId : null,
            ReviewPrBranchName = job.LinkedPullRequest?.BranchName ?? string.Empty,
            ReviewPrTargetBranch = job.ReviewPrTargetBranch ?? string.Empty,
            ReviewPrDescription = job.ReviewPrDescription,
            ReviewPrAuthor = job.ReviewPrAuthor,
            ReviewPrAuthorVerified = job.ReviewPrAuthorVerified,
            LinkedIssueContexts = job.LinkedIssueContexts
        });
        run.RepositoryName = repoProvider.RepositoryFullName;
        run.BaseBranch = repoProvider.BaseBranch;
        run.ModelName = agentProvider.Model;
        run.PipelineProviderConfigId = job.PipelineProviderConfigId;
        run.LinkedPullRequest = job.LinkedPullRequest;
        run.ProjectId = job.ProjectId;
        run.ProjectName = job.ProjectName;
        run.StackLabels = job.StackLabels;
        run.PreviousFeedbackCategories = job.PreviousFeedbackCategories;
        run.EpicScope = job.EpicScope;

        run.IssueLabels = job.IssueDetail.Labels;
        run.IsSubjectAuthorVerified = job.IssueDetail.IsAuthorVerified;
        run.HasOutsideInput = !job.IssueDetail.IsAuthorVerified
            || job.IssueComments?.Any(c => c.IsVerified == false) == true
            || job.LinkedIssueContexts?.Any(i => !i.IsAuthorVerified) == true;
        run.CommitType = ConventionalCommitTypes.Resolve(job.IssueDetail.Description, job.IssueDetail.Labels);

        // Orchestrators
        var agentExecution = new AgentPhaseExecutor(_logger);
        var prOrchestrator = new PullRequestOrchestrator(_logger);
        var qualityGates = new QualityGateExecutor(_qualityGateValidator, prOrchestrator, new CiLogWriter(_logger), _feedbackService, _logger, _historyService);
        BrainSyncService? brainSync = _brainUpdateService is not null
            ? new BrainSyncService(_brainUpdateService, _logger)
            : null;

        // SignalR communication is encapsulated in PipelineSignalRReporter which owns the
        // serialization semaphore and all *InternalAsync methods. Manually disposed via
        // await reporter.DisposeAsync() in the finally block, which drains in-flight sends
        // before releasing the semaphore.
        var reporter = _reporterFactory.Create(connection, outputBatcher, job.JobId, run, onStepChanged);

        // Wrap all post-reporter construction in try/catch so that if anything throws
        // (including CreateLinkedTokenSource or record construction), the reporter and
        // any partially-created CTS are disposed before the exception propagates.
        CancellationTokenSource? localCts = null;
        try
        {
            localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            // Test seam: allows unit tests to inject a failure after CTS creation
            // to exercise the catch block's cleanup logic. No-op in production (null by default).
            _testThrowAfterCtsCreation?.Invoke();

            // Build result with a mutable StepContext reference for the EmitOutputLine delegate.
            // The delegate captures 'result' so that when StepContext is set later (after CreateStepContext),
            // subsequent calls to EmitOutputLine will use the populated context for secret masking.
            PipelineExecutionBuildResult? result = null;

            // Fire-and-forget wrappers delegating to the reporter.
            // context.InjectedSecrets is null until RunEnvironmentSetupStep populates it, so output before that
            // step is masked only with the MCP servers' credentials (no other secrets exist yet).
            var mcpSecrets = TriageSecretMasking.McpSecrets(job.McpServers);
            void TransitionTo(PipelineStep step) => reporter.TransitionTo(step, ct);
            void ReportQualityGateResult(QualityGateReport report) => reporter.ReportQualityGateResult(report, ct);
            void ReportPipelineRunEvent(PipelineRunEventReport report) => reporter.ReportPipelineRunEvent(report, ct);
            void EmitOutputLine(string line) => reporter.EmitOutputLine(SecretMasker.Mask(line, mcpSecrets), result?.StepContext, ct);

            var prContext = new PullRequestCreationContext
            {
                RepoProvider = repoProvider,
                AgentProvider = agentProvider,
                BrainProvider = brainProvider,
                BrainSync = brainSync,
                Config = config,
                IssueOps = issueOps,
                Job = job,
                PrOrchestrator = prOrchestrator,
                EmitOutputLine = EmitOutputLine,
                ReportStepTransition = (step, token) => reporter.ReportStepTransitionAsync(step, token)
            };

            // Build step context
            var executionContext = new PipelineExecutionContext
            {
                Job = job,
                Run = run,
                Config = config,
                RepoProvider = repoProvider,
                AgentProvider = agentProvider,
                BrainProvider = brainProvider,
                BrainSync = brainSync,
                PipelineProvider = pipelineProvider,
                IssueOps = issueOps,
                PrOrchestrator = prOrchestrator,
                AgentExecution = agentExecution,
                QualityGates = qualityGates,
                LocalCts = localCts,
                PrContext = prContext,
                TransitionTo = TransitionTo,
                EmitOutputLine = EmitOutputLine,
                ReportQualityGateResult = ReportQualityGateResult,
                ReportPipelineRunEvent = ReportPipelineRunEvent
            };

            result = new PipelineExecutionBuildResult
            {
                Run = run,
                ExecutionContext = executionContext,
                Reporter = reporter,
                LocalCts = localCts,
                EmitOutputLine = EmitOutputLine
            };

            return result;
        }
        catch
        {
            localCts?.Dispose();
            await reporter.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Backward-compatible overload accepting individual parameters.
    /// Used by tests and callers that do not yet use <see cref="PipelineBuildRequest"/>.
    /// </summary>
    public Task<PipelineExecutionBuildResult> Build( // NOSONAR S107 — convenience overload delegates to PipelineBuildRequest
        JobAssignmentMessage job,
        PipelineConfiguration config,
        IRepositoryProvider repoProvider,
        IAgentProvider agentProvider,
        IRepositoryProvider? brainProvider,
        IPipelineProvider? pipelineProvider,
        OrchestratorProxy issueOps,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?>? onStepChanged,
        CancellationToken ct)
        => Build(new PipelineBuildRequest(job, config, repoProvider, agentProvider, brainProvider,
            pipelineProvider, issueOps, connection, outputBatcher, onStepChanged, ct));

    /// <summary>
    /// Creates the <see cref="PipelineStepContext"/> that carries all dependencies needed by
    /// individual pipeline steps. Wires up <see cref="AgentCallbacks"/> with the correct
    /// delegates for PR creation, label swaps, and brain sync reporting.
    /// </summary>
    internal PipelineStepContext CreateStepContext(
        PipelineExecutionContext inputs,
        PipelineSignalRReporter reporter,
        CancellationToken ct)
    {
        var callbacks = BuildAgentCallbacks(inputs, reporter, ct);

        var ctx = PipelineStepContext.ForAgent(
            services: new PipelineStepContextServices
            {
                Run = inputs.Run,
                Config = inputs.Config,
                RepoProvider = inputs.RepoProvider,
                AgentProvider = inputs.AgentProvider,
                BrainProvider = inputs.BrainProvider,
                PipelineProvider = inputs.PipelineProvider,
                Cts = inputs.LocalCts,
                ConfigStore = new NullConfigurationStore(),
                Callbacks = callbacks,
                IssueOps = inputs.IssueOps,
                AgentExecution = inputs.AgentExecution,
                QualityGates = inputs.QualityGates,
                BrainSync = inputs.BrainSync,
                PrOrchestrator = inputs.PrOrchestrator,
                Logger = _logger,
                QualityGateValidator = _qualityGateValidator,
                ReportPipelineRunEvent = inputs.ReportPipelineRunEvent
            },
            issue: inputs.Job.IssueDetail,
            parsedIssue: inputs.Job.ParsedIssue,
            issueComments: inputs.Job.IssueComments,
            preResolvedReviewerConfigs: inputs.Job.ReviewerConfigs,
            preResolvedQualityGateConfigs: inputs.Job.QualityGateConfigs,
            projectContext: inputs.Job.ProjectContext);

        // Propagate dispatch-level staleness detection results to the step context
        // so AnalyzeCodeStep can use ForceRefreshAnalysis and set OTel tags correctly.
        ctx.ForceRefreshAnalysis = inputs.Job.ForceRefreshAnalysis;
        ctx.StalenessSignal = inputs.Job.StalenessSignal;
        ctx.AnalysisRefreshCount = inputs.Job.AnalysisRefreshCount;

        // The project review: its reviewers join the code review, and its repositories are cloned for them
        ctx.ProjectReviewers = inputs.Job.ProjectReviewers;
        ctx.ProjectReviewRepositories = inputs.Job.ProjectReviewRepositories;

        return ctx;
    }

    private AgentCallbacks BuildAgentCallbacks(
        PipelineExecutionContext inputs, PipelineSignalRReporter reporter, CancellationToken ct) =>
        new(
            new AgentCallbacksContext(
                inputs.IssueOps,
                inputs.Run,
                inputs.PrOrchestrator,
                inputs.RepoProvider,
                inputs.ReportQualityGateResult,
                (r, isDraft, token) => CreatePullRequestAsync(r, isDraft, inputs.PrContext, token)),
            inputs.TransitionTo,
            inputs.EmitOutputLine,
            async (contextLoaded, fileCount) => await reporter.ReportBrainSyncResultAsync(contextLoaded, fileCount, ct),
            rewriteBrainInbox: BuildRewriteBrainInbox(inputs),
            recheckGateConfig: (run, token) => RecheckGateConfigAsync(inputs, run, token));

    private Func<PipelineRun, CancellationToken, Task>? BuildRewriteBrainInbox(PipelineExecutionContext inputs)
    {
        var brainSync = inputs.BrainSync;
        var brainProvider = inputs.BrainProvider;
        if (brainSync is null || brainProvider is null)
            return null;

        return (run, token) => RewriteBrainInboxAsync(inputs, brainSync, brainProvider, run, token);
    }

    /// <summary>
    /// The run's output secrets (spec 054 req 3.5): the injected project and repository secrets plus the MCP servers'
    /// credentials. Text that leaves the pod outside <see cref="OrchestratorProxy"/> is masked with them.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> RunOutputSecrets(
        IReadOnlyCollection<KeyValuePair<string, string>> injected, IEnumerable<McpServerConfig>? mcpServers)
    {
        var secrets = new Dictionary<string, string>(TriageSecretMasking.McpSecrets(mcpServers), StringComparer.Ordinal);
        foreach (var (key, value) in injected)
            secrets[key] = value;
        return secrets;
    }

    private async Task RewriteBrainInboxAsync(
        PipelineExecutionContext inputs, BrainSyncService brainSync, IRepositoryProvider brainProvider,
        PipelineRun run, CancellationToken token)
    {
        if (run.BrainInboxFile is null || inputs.Config.BrainReadOnly) return;
        try
        {
            var finalizationService = new PullRequestFinalizationService(_logger);
            await finalizationService.WriteBrainInboxAsync(
                new BrainInboxWriteRequest(run, brainSync, brainProvider, inputs.Config,
                    IsDraft: false, CandidatesText: null,
                    RunOutputSecrets(inputs.IssueOps.SecretsToMask, inputs.Job.McpServers),
                    inputs.EmitOutputLine), token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.Warning(ex, "RewriteBrainInbox failed for {RunId}", run.RunId); }
    }

    private async Task RecheckGateConfigAsync(
        PipelineExecutionContext inputs, PipelineRun run, CancellationToken token)
    {
        try
        {
            await new PullRequestFinalizationService(_logger).RecheckGateConfigAfterRetryAsync(
                run, inputs.RepoProvider, inputs.EmitOutputLine, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.Warning(ex, "RecheckGateConfig failed for {RunId}", run.RunId); }
    }

    private async Task CreatePullRequestAsync(
        PipelineRun run, bool isDraft,
        PullRequestCreationContext context, CancellationToken ct)
    {
        if (_finalization is null)
        {
            throw new InvalidOperationException(
                "CreatePullRequestAsync requires a PullRequestFinalizationService, but none was provided to the constructor. " +
                "Ensure the PipelineExecutionContextBuilder is constructed with a non-null 'finalization' parameter.");
        }

        var request = new PrCreationRequest
        {
            Run = run,
            IsDraft = isDraft,
            PrOrchestrator = context.PrOrchestrator,
            RepoProvider = context.RepoProvider,
            AgentProvider = context.AgentProvider,
            BrainProvider = context.BrainProvider,
            BrainSync = context.BrainSync,
            Config = context.Config,
            Issue = context.Job.IssueDetail,
            IssueComments = context.Job.IssueComments,
            FeedbackService = _feedbackService,
            HistoryService = _historyService,
            EmitOutputLine = context.EmitOutputLine,
            TransitionCallback = step => context.ReportStepTransition?.Invoke(step, ct) ?? Task.CompletedTask,
            Secrets = RunOutputSecrets(context.IssueOps.SecretsToMask, context.Job.McpServers),
        };

        // A rework run adds commits to the pull request that already exists; it never creates or rewrites one.
        if (run.RunType == PipelineRunType.Rework)
            await _finalization.FinalizeReworkAsync(request, ct);
        else
            await _finalization.RunFullPrCreationAsync(request, ct);
    }

    /// <summary>
    /// Groups the context parameters for <see cref="AgentCallbacks"/> that are not delegates,
    /// reducing its primary constructor to ≤ 7 parameters (S107).
    /// </summary>
    private sealed record AgentCallbacksContext(
        OrchestratorProxy IssueOps,
        PipelineRun Run,
        PullRequestOrchestrator PrOrchestrator,
        IRepositoryProvider RepoProvider,
        Action<QualityGateReport> ReportQualityGateResult,
        Func<PipelineRun, bool, CancellationToken, Task> CreatePullRequest);

    /// <summary>
    /// Adapts the agent executor's callback methods to <see cref="IPipelineCallbacks"/>.
    /// Routes label swaps based on <see cref="PipelineRun.LabelTargetKind"/>:
    /// Implementation runs swap labels on issues, Review runs swap labels on PRs.
    /// </summary>
    private sealed class AgentCallbacks(
        AgentCallbacksContext context,
        Action<PipelineStep> transitionTo,
        Action<string> emitOutputLine,
        Func<bool, int, Task> reportBrainSyncResult,
        Func<PipelineRun, CancellationToken, Task>? rewriteBrainInbox = null,
        Func<PipelineRun, CancellationToken, Task>? recheckGateConfig = null) : PipelineCallbacksBase
    {
        protected override PipelineRun Run => context.Run;
        public override void TransitionTo(PipelineStep step) => transitionTo(step);
        public override void EmitOutputLine(string line) => emitOutputLine(line);
        public override void NotifyChange() { }
        public override Task AddRunToHistoryAsync(PipelineRun run) => Task.CompletedTask;
        public override Task UpdateFileChangeStats(PipelineRun run)
            => context.PrOrchestrator.UpdateFileChangeStatsAsync(run, context.RepoProvider);
        public override Task SwapAgentLabel(IssueIdentifier issueIdentifier, string label, CancellationToken ct)
            => context.IssueOps.SwapLabelAsync(issueIdentifier, label, GetLabelTargetKind(), ct);
        public override Task RemoveAllAgentLabels(IssueIdentifier issueIdentifier, CancellationToken ct)
            => context.IssueOps.SwapLabelAsync(issueIdentifier, string.Empty, GetLabelTargetKind(), ct);
        public override void ReportQualityGateResult(QualityGateReport report)
            => context.ReportQualityGateResult(report);
        public override Task CreatePullRequest(PipelineRun run, bool isDraft, CancellationToken ct)
            => context.CreatePullRequest(run, isDraft, ct);
        protected override Task CreateDraftPrCoreAsync(PipelineRun run, CancellationToken ct)
            => context.PrOrchestrator.CreateDraftPrIfNotExistsAsync(run, context.RepoProvider, ct);
        protected override void LogDraftPrFailure(PipelineRun run, Exception ex)
        {
            Serilog.Log.Warning(ex, "Agent {RunId} failed to create draft PR, continuing", run.RunId);
        }
        public override Task FinalizePullRequest(PipelineRun run, bool isDraft, CancellationToken ct)
            => CreatePullRequest(run, isDraft, ct);
        public override Task ReportBrainSyncResult(bool contextLoaded, int knowledgeFileCount)
            => reportBrainSyncResult(contextLoaded, knowledgeFileCount);

        public override Task RewriteBrainInbox(PipelineRun run, CancellationToken ct)
            => rewriteBrainInbox?.Invoke(run, ct) ?? Task.CompletedTask;

        public override Task RecheckGateConfig(PipelineRun run, CancellationToken ct)
            => recheckGateConfig?.Invoke(run, ct) ?? Task.CompletedTask;
    }
}

/// <summary>
/// Groups the parameters for <see cref="PipelineExecutionContextBuilder.Build"/>
/// to reduce method parameter count (S107).
/// </summary>
internal sealed record PipelineBuildRequest(
    JobAssignmentMessage Job,
    PipelineConfiguration Config,
    IRepositoryProvider RepoProvider,
    IAgentProvider AgentProvider,
    IRepositoryProvider? BrainProvider,
    IPipelineProvider? PipelineProvider,
    OrchestratorProxy IssueOps,
    Func<Microsoft.AspNetCore.SignalR.Client.HubConnection> Connection,
    OutputBatcher OutputBatcher,
    Action<PipelineStep?>? OnStepChanged,
    CancellationToken Ct);
