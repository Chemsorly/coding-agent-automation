using CodingAgent.Web.TestUtilities;
using CodingAgent.Web.E2ETests.Fakes;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Kubernetes;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Web.E2ETests.Infrastructure;

/// <summary>
/// Base class for E2E tests that assert on state rather than on pages — WorkItem rows, hub
/// traffic, run history, and the Jobs the app would have created in a cluster. No Playwright, so
/// these run anywhere; <see cref="E2ETestBase"/> is the browser-driving sibling and shares the
/// same <see cref="E2EFixture"/>.
///
/// This merges what used to be three base classes — <c>DbModeE2ETestBase</c>,
/// <c>K8sModeE2ETestBase</c> and <c>K8sChatE2ETestBase</c> — one per deployment mode. Spec 041
/// left a single mode, so the split described nothing; the helpers were disjoint and are simply
/// collected here.
/// </summary>
public abstract class HeadlessE2ETestBase : IAsyncLifetime
{
    protected E2EFixture Fixture { get; }

    /// <summary>
    /// Where <c>FakeAgentClient</c> connects. This is the Pipeline API, not the Blazor app:
    /// Spec 044 removed <c>MapHub&lt;AgentHub&gt;</c> from the monolith, so connecting there
    /// fails negotiate with 405.
    /// </summary>
    protected string BaseUrl => Fixture.AgentHubUrl;

    /// <summary>Alias for <see cref="BaseUrl"/>; both point at the Pipeline API hub here.</summary>
    protected string AgentHubUrl => Fixture.AgentHubUrl;

    protected HeadlessE2ETestBase(E2EFixture fixture)
    {
        Fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        // Reset all state between tests
        await Fixture.ResetAllAsync();

        // Guard: verify DI replacement worked
        var factory = Fixture.ApiServices.GetRequiredService<IProviderFactory>();
        if (factory is not FakeProviderFactory)
            throw new InvalidOperationException(
                $"DI replacement failed: IProviderFactory resolved as {factory.GetType().Name} instead of FakeProviderFactory");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // ── Dispatch Helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Dispatches an issue through the full pipeline:
    /// IDispatchOrchestrationService.PrepareDistributionRequestAsync → IWorkDistributor.DistributeAsync
    /// Returns the DistributionResult (contains WorkItem ID).
    /// </summary>
    protected async Task<DistributionResult> DispatchIssueAsync(
        string issueIdentifier,
        string? templateId = null,
        string? projectId = null,
        CancellationToken ct = default)
    {
        var orchService = Fixture.ApiServices.GetRequiredService<IDispatchOrchestrationService>();
        var distributor = Fixture.ApiServices.GetRequiredService<IWorkDistributor>();

        projectId ??= WellKnownIds.DefaultProjectId;
        var project = await Fixture.ConfigStore.GetProjectByIdAsync(projectId, ct)
            ?? throw new InvalidOperationException($"Project '{projectId}' not found in ConfigStore");

        // templateId used to be accepted and then ignored, so every dispatch ran against the
        // default providers no matter which template a test seeded. Tests that seed a template
        // specifically to select a different repository provider (token vending, brain sync) could
        // not work at all. Resolve from the template when one is named, and fall back to the
        // defaults otherwise so existing callers are unaffected.
        var issueProviderId = "issue-e2e";
        var repoProviderId = "repo-e2e";
        string? brainProviderId = null;

        if (!string.IsNullOrEmpty(templateId))
        {
            var templates = await Fixture.ConfigStore.LoadTemplatesForProjectAsync(projectId, ct);
            var template = templates.FirstOrDefault(t => t.Id == templateId)
                ?? throw new InvalidOperationException(
                    $"Template '{templateId}' not found in project '{projectId}'");

            issueProviderId = template.IssueProviderId;
            repoProviderId = template.RepoProviderId;
            brainProviderId = template.BrainProviderId;
        }

        // PrepareDistributionRequestAsync performs full orchestration:
        // issue fetch, label swap, profile/QG resolution, run creation, provider config preparation
        var request = await orchService.PrepareDistributionRequestAsync(
            new ImplementationDispatchOrchestrationRequest
            {
                IssueIdentifier = issueIdentifier,
                IssueProviderId = issueProviderId,
                RepoProviderId = repoProviderId,
                BrainProviderId = brainProviderId,
                PipelineProviderId = null,
                InitiatedBy = "e2e-test",
                Project = project
            },
            ct);

        if (request is null)
            return new DistributionResult(
                Success: false,
                WorkItemId: null,
                ErrorMessage: $"Orchestration failed for issue '{issueIdentifier}' " +
                    "(issue not found, no matching profile, or dedup guard rejected).");

        var distResult = await distributor.DistributeAsync(request, ct);
        return distResult;
    }

    /// <summary>
    /// Dispatches a PR review through the full pipeline:
    /// <c>IDispatchOrchestrationService.PrepareReviewDistributionRequestAsync</c> → <c>IWorkDistributor.DistributeAsync</c>.
    ///
    /// <para>
    /// Analogous to <see cref="DispatchIssueAsync"/> but for the PR review path. Unlike the
    /// implementation path, <c>PrepareReviewDistributionRequestAsync</c> requires both a
    /// <see cref="ReviewDispatchRequest"/> and a <see cref="PipelineProject"/> — this helper
    /// fetches the default project from the config store.
    /// </para>
    ///
    /// <para>
    /// The caller is responsible for connecting a <see cref="FakeAgentClient"/> before calling
    /// this method and for waiting on <c>fakeAgent.JobAssigned.Task</c> to receive the assignment.
    /// The assignment message includes <c>LinkedIssueContexts</c> for PR review runs.
    /// </para>
    /// </summary>
    /// <param name="prIdentifier">The PR number as a string (e.g., "101").</param>
    /// <param name="prTitle">The PR title.</param>
    /// <param name="prDescription">The PR body / description. Used by <c>FetchLinkedIssueContextsAsync</c> to extract closing keywords and issue URLs.</param>
    /// <param name="prBranchName">The PR head branch name.</param>
    /// <param name="prTargetBranch">The PR base/target branch name.</param>
    /// <param name="projectId">Optional project ID; defaults to <see cref="WellKnownIds.DefaultProjectId"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The distribution result.</returns>
    protected async Task<DistributionResult> DispatchPrReviewAsync(
        string prIdentifier,
        string prTitle,
        string? prDescription = null,
        string prBranchName = "feature/test-branch",
        string prTargetBranch = "main",
        string? projectId = null,
        CancellationToken ct = default)
    {
        // TODO: Both services are resolved from a root IServiceProvider (the API host's and Fixture.Factory.Services).
        // If either IDispatchOrchestrationService or IWorkDistributor is registered as Scoped,
        // resolving from the root container causes a DI lifetime mismatch (single instance outliving
        // any request scope, with potential ObjectDisposedException on a disposed dependency). This
        // mirrors the existing DispatchIssueAsync pattern. Verify both are Singleton/Transient; if
        // either is Scoped, wrap the resolution and use in a CreateScope() block.
        var orchService = Fixture.ApiServices.GetRequiredService<IDispatchOrchestrationService>();
        var distributor = Fixture.ApiServices.GetRequiredService<IWorkDistributor>();

        projectId ??= WellKnownIds.DefaultProjectId;
        var project = await Fixture.ConfigStore.GetProjectByIdAsync(projectId, ct)
            ?? throw new InvalidOperationException($"Project '{projectId}' not found in ConfigStore");

        var reviewRequest = new ReviewDispatchRequest
        {
            PrIdentifier = prIdentifier,
            PrNumber = int.Parse(prIdentifier, System.Globalization.CultureInfo.InvariantCulture),
            PrTitle = prTitle,
            PrDescription = prDescription,
            PrBranchName = prBranchName,
            PrTargetBranch = prTargetBranch,
            PrUrl = $"https://github.com/e2e-org/e2e-repo/pull/{prIdentifier}",
            IssueProviderId = "issue-e2e",
            RepoProviderId = "repo-e2e",
            InitiatedBy = "e2e-test"
        };

        var request = await orchService.PrepareReviewDistributionRequestAsync(reviewRequest, project, ct);
        if (request is null)
            return new DistributionResult(
                Success: false,
                WorkItemId: null,
                ErrorMessage: $"Orchestration failed for PR '{prIdentifier}' " +
                    "(issue not found, no matching profile, or dedup guard rejected).");

        return await distributor.DistributeAsync(request, ct);
    }

    /// <summary>
    /// Distributes work through <c>IWorkDistributor</c> directly, skipping orchestration.
    /// Use when the test is about the WorkItem row and not about issue resolution.
    /// </summary>
    protected async Task<DistributionResult> DistributeDirectlyAsync(
        string issueIdentifier,
        string agentSelector = "kiro,dotnet",
        string initiatedBy = "e2e-test",
        string issueProviderConfigId = "issue-e2e")
    {
        var distributor = Fixture.ApiServices.GetRequiredService<IWorkDistributor>();
        var request = new JobDistributionRequest
        {
            IssueIdentifier = issueIdentifier,
            IssueProviderConfigId = issueProviderConfigId,
            RepoProviderConfigId = "repo-e2e",
            AgentSelector = agentSelector,
            TimeoutSeconds = 3600,
            TaskType = WorkItemTaskType.Implementation,
            ProjectId = Guid.Parse(WellKnownIds.DefaultProjectId),
            InitiatedBy = initiatedBy
        };
        return await distributor.DistributeAsync(request, CancellationToken.None);
    }

    /// <summary>
    /// Inserts a Pending WorkItem straight into the database, bypassing both orchestration and
    /// the distributor. Use when the test is about what the dispatch loop does with a row.
    /// </summary>
    protected async Task<Guid> InsertPendingWorkItemAsync(
        string issueIdentifier,
        string agentSelector = "kiro,dotnet",
        int timeoutSeconds = 3600,
        Guid? projectId = null,
        bool routeByRepository = false,
        WorkItemTaskType taskType = WorkItemTaskType.Implementation)
    {
        var workItemId = Guid.NewGuid();
        // Spec 056: dispatch routes the row, so its request is readable and its job template is routed: by the global
        // default route, or — when one queue holds rows for several job templates — by a repository of its own.
        var repo = "repo-e2e";
        if (routeByRepository)
            repo = await Fixture.SeedRepositoryRouteAsync(agentSelector);
        else if (!string.IsNullOrEmpty(agentSelector))
            await Fixture.SeedRoutedTemplateAsync(agentSelector);
        await using var db = Fixture.DbContextFactory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = workItemId,
            TaskType = taskType,
            IssueIdentifier = issueIdentifier,
            IssueProviderConfigId = "issue-e2e",
            Status = WorkItemStatus.Pending,
            Payload = WorkItemTestData.RoutablePayload(taskType, issueIdentifier, "issue-e2e", repo),
            AgentSelector = agentSelector,
            CreatedAt = DateTimeOffset.UtcNow,
            TimeoutSeconds = timeoutSeconds,
            ProjectId = projectId ?? Guid.Parse(WellKnownIds.DefaultProjectId)
        });
        await db.SaveChangesAsync();
        return workItemId;
    }

    // ── Chat Helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Encodes a selector the way <c>ChatJobDispatcher</c> does before writing it to the
    /// <c>caa/chat-selector</c> label: normalize (which sorts the labels), then swap commas for
    /// underscores.
    ///
    /// The sort is the part that matters. A test dispatching <c>"kiro,dotnet"</c> gets a job
    /// labelled <c>dotnet_kiro</c>, so a helper that only replaced the comma looked for
    /// <c>kiro_dotnet</c> and never found the job it had just watched being created.
    /// </summary>
    private static string EncodeSelector(string agentSelector) =>
        JobTemplateStore.NormalizeLabels(agentSelector).Replace(',', '_');

    /// <summary>
    /// Dispatches a chat pod for <paramref name="agentSelector"/> and connects a
    /// <see cref="FakeAgentClient"/> as a chat agent. Returns <c>(agentId, fakeAgent)</c>.
    /// The caller is responsible for disposing the <see cref="FakeAgentClient"/>.
    /// </summary>
    protected async Task<(string agentId, FakeAgentClient fakeAgent)> DispatchChatPodAndConnectAsync(
        string agentSelector,
        string? model = null,
        string? effort = null,
        string? overrideAgentId = null)
    {
        var agentId = overrideAgentId ?? $"fake-chat-agent-{Guid.NewGuid().ToString("N")[..6]}";

        // Subscribe to ChatJobCreated BEFORE starting dispatch so the event fires into our TCS
        // on the exact job this dispatch call creates — with no dependency on insertion order,
        // poll timing, or snapshot exclusion. Each concurrent call gets its own TCS; the handler
        // unsubscribes itself after the first match so it doesn't fire again on later dispatches.
        var jobTcs = new TaskCompletionSource<V1Job>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<V1Job>? handler = null;
        handler = createdJob =>
        {
            // Unsubscribe atomically on first call so concurrent dispatches each own exactly one job.
            Fixture.K8sClient.ChatJobCreated -= handler;
            jobTcs.TrySetResult(createdJob);
        };
        Fixture.K8sClient.ChatJobCreated += handler;

        // Start dispatch — this will poll for agent connection.
        // ChatJobDispatcher lives on the API host (Spec 044/045) — use Fixture.ChatDispatcher
        // to reach it, not Fixture.Factory.ChatDispatcher (the Blazor host has no dispatcher).
        var dispatchTask = Fixture.ChatDispatcher.DispatchChatPodAsync(
            agentSelector, model, effort, CancellationToken.None);

        // Wait for the job that THIS dispatch created. The event fires synchronously inside
        // FakeKubernetesJobClient.CreateJobAsync, so the TCS completes as soon as the job
        // lands — zero polling, no ordering assumption, structurally race-free.
        // If the dispatch faults before creating a job (e.g. NoPvcAvailableException), cancel
        // the TCS so we surface the real exception rather than timing out with a cryptic message.
        V1Job job;
        try
        {
            // Propagate dispatch fault into the TCS so jobTcs.Task throws immediately.
            _ = dispatchTask.ContinueWith(
                t => jobTcs.TrySetCanceled(),
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously);

            job = await jobTcs.Task;
        }
        catch (TaskCanceledException) when (dispatchTask.IsFaulted)
        {
            await dispatchTask; // re-throws the real dispatch exception
            throw;
        }
        finally
        {
            // Ensure no dangling subscription if we exit via exception before the event fires.
            Fixture.K8sClient.ChatJobCreated -= handler;
        }

        var labels = job.Metadata?.Labels;
        string? dispatchId = null;
        if (labels is not null)
            labels.TryGetValue("caa/chat-session-id", out dispatchId);
        if (dispatchId is null)
            throw new InvalidOperationException("Chat job is missing caa/chat-session-id label");

        // Connect the fake agent with chat labels (this satisfies the dispatcher's poll loop).
        // The hub is on the API host since Spec 044, not on the Blazor app.
        //
        // Fire the SignalR handshake WITHOUT awaiting it immediately. The dispatcher's
        // ChatPodConnectTimeoutSeconds countdown started at DispatchChatPodAsync call time.
        // Awaiting ConnectAsChatAgentAsync serially (real Kestrel+WebSocket+RegisterAgent
        // round-trip, 1–3s under CI load) before handing back to the dispatcher means the
        // first 2s poll fires while the connection is still in progress. Under load the second
        // poll at t+4s can also miss, and the 10s window closes. Firing it unawaited lets the
        // SignalR handshake race in parallel with the dispatcher's first 2s sleep so the agent
        // is in the registry at or before the first poll tick.
        var fakeAgent = new FakeAgentClient(agentId, agentSelector.Split(',', StringSplitOptions.TrimEntries));
        var connectTask = fakeAgent.ConnectAsChatAgentAsync(AgentHubUrl, Fixture.ApiKey, dispatchId!);

        // Wait for both to complete: the connection must succeed before the test can proceed,
        // and the dispatcher must find the agent before returning the agentId.
        // Await the connection first (timeout matches ChatPodConnectTimeoutSeconds so a genuine
        // hang in ConnectAsChatAgentAsync fails with a clear message rather than a cryptic
        // ChatPodTimeoutException from the dispatcher), then await the dispatch result.
        await connectTask.WaitAsync(TimeSpan.FromSeconds(35));
        var returnedAgentId = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(60));

        return (returnedAgentId, fakeAgent);
    }

    /// <summary>
    /// Asserts that <paramref name="job"/> has all required K8s chat labels and
    /// container env vars.
    /// </summary>
    protected static void AssertChatJobLabels(V1Job job, string? dispatchId = null)
    {
        var labels = job.Metadata?.Labels
            ?? throw new Xunit.Sdk.XunitException("Job has no metadata labels");

        Assert.True(labels.ContainsKey("caa/chat-session-id"),
            "Job missing label: caa/chat-session-id");
        Assert.True(labels.ContainsKey("caa/chat-selector"),
            "Job missing label: caa/chat-selector");

        if (dispatchId is not null)
            Assert.Equal(dispatchId, labels["caa/chat-session-id"]);

        // Assert env vars on the first container
        var container = job.Spec?.Template?.Spec?.Containers?.FirstOrDefault()
            ?? throw new Xunit.Sdk.XunitException("Job has no containers");

        var envNames = container.Env?.Select(e => e.Name).ToHashSet() ?? new HashSet<string>();
        Assert.Contains("AGENT_CHAT_MODE", envNames);
        Assert.Equal("true", container.Env!.First(e => e.Name == "AGENT_CHAT_MODE").Value);
        Assert.Contains("AGENT_CHAT_SESSION_ID", envNames);
    }

    /// <summary>
    /// No-op — PVC claiming is stateless; there is nothing to wait for.
    /// Kept for source compatibility; callers can be updated to remove the call.
    /// </summary>
    protected static Task WaitForPvcReleasedAsync(
        string pvcName,
        TimeSpan? timeout = null)
    {
        return Task.CompletedTask;
    }

    // ── Wait Helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Polls the WorkItems table until a WorkItem matching the predicate appears, or times out.
    /// </summary>
    protected async Task<WorkItemEntity> WaitForWorkItemAsync(
        Func<WorkItemEntity, bool> predicate,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            await using var db = Fixture.DbContextFactory.CreateDbContext();
            var match = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => predicate(w));
            if (match is not null) return match;
            await Task.Delay(interval);
        }

        throw new TimeoutException(
            $"No matching WorkItem found within {(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s");
    }

    /// <summary>
    /// Polls until a specific WorkItem reaches the expected status, or times out.
    /// </summary>
    protected async Task<WorkItemEntity> WaitForWorkItemStatusAsync(
        Guid workItemId,
        WorkItemStatus expectedStatus,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            await using var db = Fixture.DbContextFactory.CreateDbContext();
            var item = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId);
            if (item?.Status == expectedStatus) return item;
            await Task.Delay(interval);
        }

        // Final check with diagnostic info
        await using var finalDb = Fixture.DbContextFactory.CreateDbContext();
        var finalItem = await finalDb.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId);
        throw new TimeoutException(
            $"WorkItem {workItemId} did not reach status {expectedStatus} within " +
            $"{(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s. " +
            $"Current status: {finalItem?.Status.ToString() ?? "NOT FOUND"}");
    }

    /// <summary>
    /// Polls until a WorkItem reaches any terminal status (Failed or Cancelled), then returns it.
    /// Queries by ID only so EF Core can translate the predicate to SQL; the status check is
    /// performed in-memory after retrieval. Use this instead of WaitForWorkItemAsync with a
    /// compound predicate when the expected terminal status is non-deterministic.
    /// </summary>
    protected async Task<WorkItemEntity> WaitForWorkItemByIdUntilTerminalAsync(
        Guid workItemId,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            await using var db = Fixture.DbContextFactory.CreateDbContext();
            var item = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId);
            if (item is { Status: WorkItemStatus.Failed or WorkItemStatus.Cancelled }) return item;
            await Task.Delay(interval);
        }

        await using var finalDb = Fixture.DbContextFactory.CreateDbContext();
        var finalItem = await finalDb.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId);
        throw new TimeoutException(
            $"WorkItem {workItemId} did not reach a terminal status (Failed or Cancelled) within " +
            $"{(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s. " +
            $"Current status: {finalItem?.Status.ToString() ?? "NOT FOUND"}");
    }

    /// <summary>Polls until the fake K8s client has at least the expected number of created jobs.</summary>
    protected async Task WaitForK8sJobCreatedAsync(int expectedCount = 1, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < deadline)
        {
            if (Fixture.K8sClient.CreatedJobs.Count >= expectedCount)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        throw new TimeoutException(
            $"Expected {expectedCount} K8s Job(s), got {Fixture.K8sClient.CreatedJobs.Count} within " +
            $"{(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s");
    }

    /// <summary>
    /// Polls <see cref="FakeKubernetesJobClient.ChatJobs"/> until a job with a
    /// <c>caa/chat-selector</c> label matching <paramref name="agentSelector"/> appears.
    /// </summary>
    protected async Task WaitForChatJobCreatedAsync(
        string agentSelector,
        TimeSpan? timeout = null)
    {
        var encodedSelector = EncodeSelector(agentSelector);
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));

        while (DateTime.UtcNow < deadline)
        {
            var job = Fixture.K8sClient.GetChatJobBySelector(encodedSelector);
            if (job is not null) return;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException(
            $"Chat job for selector '{agentSelector}' (encoded: '{encodedSelector}') " +
            $"not created within {(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s. " +
            $"ChatJobs: [{string.Join(", ", Fixture.K8sClient.ChatJobs.Keys)}]");
    }

    /// <summary>
    /// Polls the history service until a run matching the predicate appears, or times out.
    /// </summary>
    protected async Task<PipelineRunSummary> WaitForHistoryAsync(
        Func<PipelineRunSummary, bool> predicate,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            var runs = (await Fixture.HistoryService.GetRunHistoryAsync());
            var match = runs.FirstOrDefault(predicate);
            if (match is not null) return match;
            await Task.Delay(interval);
        }

        throw new TimeoutException(
            $"No matching run appeared in history within {(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s");
    }

    /// <summary>
    /// Polls a condition until it returns true, or times out.
    /// </summary>
    protected static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(interval);
        }

        throw new TimeoutException(
            $"Condition not met within {(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s");
    }

    /// <summary>
    /// Polls an async condition until it returns true, or times out.
    /// </summary>
    protected static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(100);

        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(interval);
        }

        throw new TimeoutException(
            $"Condition not met within {(timeout ?? TimeSpan.FromSeconds(30)).TotalSeconds}s");
    }
}
