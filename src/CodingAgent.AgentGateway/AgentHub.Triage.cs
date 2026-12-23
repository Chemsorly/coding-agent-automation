using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;

namespace CodingAgent.AgentGateway;

public sealed partial class AgentHub
{
    // ── Triage ──

    /// <summary>
    /// Records the result of the caller's own triage run. <see cref="RequiresActiveJobAttribute"/> binds the
    /// job to the calling agent; <see cref="IHubTriageOperations.RecordResultAsync"/> checks that the job is a
    /// triage run and finds its triage from the WorkItem record.
    /// Called by the agent's <c>OrchestratorProxy.ReportTriageResultAsync</c>.
    /// </summary>
    [RequiresActiveJob]
    public Task ReportTriageResult(JobId jobId, string resultJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(resultJson);

        if (_triageOps is null)
            throw new HubException("Triage results are not accepted by this host");

        // Not tied to the connection: a result the agent sent is recorded even if it disconnects meanwhile
        return _triageOps.RecordResultAsync(jobId, resultJson, CancellationToken.None);
    }
}
