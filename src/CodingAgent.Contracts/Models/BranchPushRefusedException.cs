namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Thrown when a branch push is refused because someone else pushed to the branch during the run and their changes
/// conflict with the run's, or because the branch history was rewritten during the run. Neither a retry nor a code fix
/// by the agent can resolve it.
/// </summary>
public sealed class BranchPushRefusedException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
