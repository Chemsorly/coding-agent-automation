using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.LeaderElection;
using k8s.Models;
using Serilog;

namespace CodingAgent.JobController.Reconciliation;

/// <summary>
/// Leader-elected BackgroundService that reconciles K8s Job state with WorkItem state.
/// Runs under the same dispatch leader lease. Each poll cycle of <see cref="LeaderElectedPollingService"/>
/// runs four tasks concurrently:
/// - Reconciliation (completed/failed jobs → post status)
/// - Timeout enforcement (session max duration)
/// - Dispatched timeout sweep (short-circuit orphaned claims)
/// - Orphan cleanup (stale Jobs with no active WorkItem)
/// </summary>
// ReconciliationService was changed from sealed to public class to allow
// TestableReconciliationService to subclass it in tests. This is a test-driven design leak.
// Consider injecting PollIntervalSeconds via constructor/options and restoring sealed, or
// using [InternalsVisibleTo] with an internal class instead.
public class ReconciliationService : LeaderElectedPollingService
{
    // Logger is stored as an instance field so tests can inject a capturing logger
    // without touching the process-global Serilog.Log.Logger.
    private readonly Serilog.ILogger _log;

    private readonly ReconciliationLoop _loop;

    protected override string ServiceName => "ReconciliationService";
    protected override int PollIntervalSeconds => 30; // fixed; reconciliation doesn't need to match dispatch cadence

    public ReconciliationService(
        ILeaderElectionService leaderElection,
        ReconciliationLoop loop,
        Serilog.ILogger? logger = null)
        : base(leaderElection, logger: logger) // no rate limiter — reconciliation doesn't need throttling
    {
        ArgumentNullException.ThrowIfNull(leaderElection);
        ArgumentNullException.ThrowIfNull(loop);
        _loop = loop;
        _log = (logger ?? Serilog.Log.Logger).ForContext<ReconciliationService>();
    }

    /// <summary>
    /// Clears the loop's per-term caches, then runs the poll loop of the base class.
    /// </summary>
    protected override Task RunLeadershipTermAsync(CancellationToken ct)
    {
        // A new term must post the status of each finished Job still in the cluster once more.
        _loop.OnLeadershipAcquired();
        return base.RunLeadershipTermAsync(ct);
    }

    protected override async Task OnPollCycleAsync(CancellationToken ct)
    {
        _log.Debug("ReconciliationService: starting reconciliation cycle");

        // Fetch the managed job list once and share it across the three job-dependent tasks.
        // This reduces K8s API calls from three identical list queries per cycle to one, and
        // eliminates intra-cycle snapshot divergence (e.g. ReconcileOnce and CleanupOrphans
        // seeing different states for the same job when it completes mid-cycle).
        // EnforceTimeoutsAsync does not use the job list and always runs regardless.
        V1JobList jobs;
        try
        {
            jobs = await _loop.FetchManagedJobsAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "ReconciliationService: failed to fetch managed Job list — skipping job-dependent tasks this cycle");
            await RunSafe(_loop.EnforceTimeoutsAsync(ct), "EnforceTimeouts", ct);
            return;
        }

        // Run all reconciliation tasks concurrently within the same poll cycle.
        // NOTE: ReconcileOnceAsync reads and writes _reconciledTerminalIds (a plain HashSet<Guid>
        // in ReconciliationLoop) sequentially within its own iteration, so the Task.WhenAll here
        // is safe under the confirmed single-threaded invariant: only one ReconcileOnceAsync runs
        // per cycle, and the other three tasks (EnforceTimeoutsAsync, EnforceDispatchedTimeoutAsync,
        // CleanupOrphansAsync) do not access that field. If ReconcileOnceAsync is ever invoked
        // concurrently with itself or with OnLeadershipAcquired, replace the HashSet with
        // ConcurrentDictionary<Guid, byte> or add a lock in ReconciliationLoop.
        // The shared V1JobList snapshot is read-only across all three tasks — no locking needed.
        await Task.WhenAll(
            RunSafe(_loop.ReconcileOnceAsync(jobs, ct), "ReconcileOnce", ct),
            RunSafe(_loop.EnforceTimeoutsAsync(ct), "EnforceTimeouts", ct),
            RunSafe(_loop.EnforceDispatchedTimeoutAsync(jobs, ct), "EnforceDispatchedTimeout", ct),
            RunSafe(_loop.CleanupOrphansAsync(jobs, ct), "CleanupOrphans", ct));
    }

    private async Task RunSafe(Task task, string name, CancellationToken ct)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected on leadership loss
        }
        catch (Exception ex) when (IsTransientPollingException(ex))
        {
            _log.Warning(ex, "ReconciliationService: transient error in {Task} — will retry next cycle", name);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "ReconciliationService: unhandled error in {Task}", name);
        }
    }
}
