# Issue Operations Proxy — SignalR Method Reference

Internal reference for how agent containers proxy issue operations through the orchestrator.

## Design

Agents do NOT receive `IIssueProvider` credentials directly. All issue operations are proxied through SignalR to the orchestrator, which resolves the `IIssueProvider` from the run's `IssueProviderConfigId`.

## Method Mapping

| Operation | Agent Method | Hub Method |
|-----------|-------------|------------|
| Create issue | `CreateIssueAsync` | `RequestCreateIssue` |
| Create issue (cross-provider) | `CreateIssueForProviderAsync` | `RequestCreateIssueForProvider` |
| List open issues | `ListOpenIssuesAsync` | `RequestListOpenIssues` |
| List closed issues | `ListClosedIssuesAsync` | `RequestListClosedIssues` |
| List open issues (cross-provider) | `ListOpenIssuesForProviderAsync` | `RequestListOpenIssuesForProvider` |
| List closed issues (cross-provider) | `ListClosedIssuesForProviderAsync` | `RequestListClosedIssuesForProvider` |
| Get issue details | `GetIssueAsync` | `RequestGetIssue` |
| List comments | `ListCommentsAsync` | `RequestListComments` |
| Update comment | `UpdateCommentAsync` | `RequestUpdateComment` |
| Post comment | `PostCommentAsync` | `RequestPostComment` |
| Change labels | `SwapLabelAsync` | `RequestLabelChange` |
| Refresh token | `RequestTokenRefreshAsync` | `RequestTokenRefresh` |
| Report a triage result | `ReportTriageResultAsync` | `ReportTriageResult` |

The cross-provider methods, like `RequestCreateIssueForProvider`, resolve the provider from the config ID the agent passes. The hub accepts a tracker other than the run's own only for a project epic's decomposition run, and, for listing issues only, for a triage run (any enabled tracker of its project).

Triage runs never create issues: the hub refuses `RequestCreateIssue` and `RequestCreateIssueForProvider` for them, because issues are created from the reviewed drafts in the app. `ReportTriageResult` ([RequiresActiveJob]) stores the result for the caller's own Triage WorkItem: the triage's key, project and source come from the WorkItem record, never from the agent, and a non-triage run is refused. An operator triage (`triage:{id}` on the `triage` tracker) has no issue, so its label and comment operations are skipped.

The hub decides the scope of a refreshed token, whatever the agent asks for. `AgentTokenRefreshService` takes it from the run type: the in-memory run, which the API builds from the stored work item, or else the work item's record (`RepositoryTokenScopes`, the same rule as at claim time; see [Deployment — Token Vending](../deployment.md#token-vending)). Only an implementation run's repository token can push; a review's can write pull requests, a refactoring scan's issues, every other run's only reads. The CI token reads Actions only for an implementation run. A run that is in neither place gets a read-only token; a failed read of the record hands out no token. `RequestTokenRefresh` still logs a request for issue permission from any run but a refactoring scan's repository token with a Warning and counts it in `token_vending.scope_refused`; the flag itself no longer changes the scope. The parameter stays for wire compatibility. Static tokens ignore the scope, as before.

This keeps the agent's credential surface minimal: private keys never reach an agent pod, and an agent gets only the tokens of its own run's repositories.
