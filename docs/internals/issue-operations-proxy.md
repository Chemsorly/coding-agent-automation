# Issue Operations Proxy — SignalR Method Reference

Internal reference for how agent containers proxy issue operations through the orchestrator.

## Design

Agents do NOT receive `IIssueProvider` credentials directly. All issue operations are proxied through SignalR to the orchestrator, which resolves the `IIssueProvider` from the run's `IssueProviderConfigId`.

Every method below is bound to the caller's active job (`[RequiresActiveJob]`). A re-registering agent gets its run back only while the run's work item is live: one that succeeded, failed or was cancelled is never made an agent's active job again, so these methods stay closed for finished work even to that work item's own key. A requeued work item is Pending again and can be resumed.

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

Only a decomposition run creates issues: its phase 2 creates the sub-issues of a plan a person approved. The hub refuses `RequestCreateIssue` and `RequestCreateIssueForProvider` for every other run, and for a job whose run and work item it can't find. The in-memory run decides when the hub has one (only phase 2 passes); otherwise the work item's task type does. Triage runs are among the refused: their issues are created from the reviewed drafts in the app. Refactoring scans file their issues with a token for their template's issue tracker and don't use these methods.

`RequestUpdateComment` edits a comment only on the run's own issue, which the hub takes from the run (or its work item); a call that names another issue is refused. The provider then reads the comment first and edits it only if it is on that issue and the pipeline's own account wrote it: an edited comment keeps its author, so editing someone else's would put words in their name. GitHub learns the token's account from the GraphQL `viewer` (an App installation token answers with its `<app>[bot]` login) and reads the comment's issue from its URL; GitLab reads the note through the issue and compares its author with the token's user.

`RequestLabelChange` never sets a label that marks a human approval (`AgentLabels.DispatchGatedLabels`), and neither does the final label of a completion: see [decisions.md](decisions.md#agents-cant-set-labels-that-mark-a-human-approval).

`ReportTriageResult` ([RequiresActiveJob]) stores the result for the caller's own Triage WorkItem: the triage's key, project and source come from the WorkItem record, never from the agent, and a non-triage run is refused. An operator triage (`triage:{id}` on the `triage` tracker) has no issue, so its label and comment operations are skipped.

The hub decides the scope of a refreshed token, whatever the agent asks for. `AgentTokenRefreshService` takes it from the run type: the in-memory run, which the API builds from the stored work item, or else the work item's record (`RepositoryTokenScopes`, the same rule as at claim time; see [Deployment — Token Vending](../deployment.md#token-vending)). Only the repository token of an implementation or a PR rework run can push; a review's can write pull requests, a refactoring scan's issues, every other run's only reads. A brain review gets a token for its brain only: the hub refuses any other kind, because the review reads what the runs of several repositories wrote. The CI token reads Actions only for those two run types. A refactoring scan asks for `ProviderKind.Issue` and gets a token for the issue tracker of the template stored with its work item. It never names the tracker, and when the tracker is not found it gets no token. Any other run that asks for this kind gets a read-only token for its code repository. A run that is in neither place gets a read-only token; a failed read of the record hands out no token. `RequestTokenRefresh` still logs a request for issue permission from any run but a refactoring scan's repository token with a Warning and counts it in `token_vending.scope_refused`; the flag itself no longer changes the scope. The parameter stays for wire compatibility. Static tokens ignore the scope, as before.

This keeps the agent's credential surface minimal: private keys never reach an agent pod, and an agent gets only the tokens of its own run's repositories.
