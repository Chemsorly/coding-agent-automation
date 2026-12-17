using System.Collections.Concurrent;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// The workspace-to-main-session map every agent provider shares: the first session started in a
/// workspace is its main conversation, which <c>UseResume</c> continues. Later fresh sessions are
/// isolated calls (reviewers, review agents) and do not take its place.
/// </summary>
/// <remarks>
/// One instance per provider: the session IDs belong to the provider's own CLI or server. Workspace
/// keys are compared ordinally, because agent pods run on Linux where paths are case-sensitive and
/// every key is the full path of a generated workspace.
/// </remarks>
public sealed class WorkspaceSessionRegistry
{
    private readonly ConcurrentDictionary<string, string> _mainByWorkspace = new(StringComparer.Ordinal);

    /// <summary>
    /// The session a call runs in, and whether that is the workspace's main conversation: a non-empty
    /// explicit ID wins; <c>UseResume</c> continues the main conversation, or starts it when there is
    /// none; an isolated call starts it only in a workspace that has none yet.
    /// </summary>
    /// <param name="resumeSessionId">The request's explicit session ID; null or empty names none.</param>
    /// <param name="useResume">Whether the call continues the workspace's main conversation.</param>
    /// <param name="workspacePath">The workspace the call runs in.</param>
    public SessionSelection Resolve(string? resumeSessionId, bool useResume, string workspacePath)
    {
        var mainSessionId = GetMainSession(workspacePath);
        if (!string.IsNullOrEmpty(resumeSessionId))
            return new SessionSelection(resumeSessionId, resumeSessionId == mainSessionId);
        if (useResume)
            return new SessionSelection(mainSessionId, true);
        return new SessionSelection(null, mainSessionId is null);
    }

    /// <summary>The workspace's main conversation; null when none is known.</summary>
    public string? GetMainSession(string workspacePath) =>
        _mainByWorkspace.TryGetValue(Normalize(workspacePath), out var sessionId) ? sessionId : null;

    /// <summary>True when the workspace already has a main conversation.</summary>
    public bool HasMainSession(string workspacePath) => _mainByWorkspace.ContainsKey(Normalize(workspacePath));

    /// <summary>
    /// Remembers <paramref name="sessionId"/> as the workspace's main conversation when it has none.
    /// Returns true only when this call's ID became the main one, so a caller can keep its own
    /// last-known-session state in step.
    /// </summary>
    public bool TryAddMainSession(string workspacePath, string sessionId) =>
        _mainByWorkspace.TryAdd(Normalize(workspacePath), sessionId);

    /// <summary>Makes <paramref name="sessionId"/> the workspace's main conversation, replacing the old one.</summary>
    public void ReplaceMainSession(string workspacePath, string sessionId) =>
        _mainByWorkspace[Normalize(workspacePath)] = sessionId;

    /// <summary>
    /// Forgets the workspace's main conversation when it is <paramref name="sessionId"/>, so a stale
    /// session reported by one call does not drop a main conversation another call recorded. Returns
    /// true when the entry was removed.
    /// </summary>
    public bool TryEvict(string workspacePath, string sessionId) =>
        _mainByWorkspace.TryRemove(new KeyValuePair<string, string>(Normalize(workspacePath), sessionId));

    /// <summary>Every main conversation of the provider, one per workspace; a snapshot for enumeration.</summary>
    public IReadOnlyCollection<string> GetMainSessionIds() => _mainByWorkspace.Values.ToArray();

    /// <summary>Forgets every workspace's main conversation.</summary>
    public void Clear() => _mainByWorkspace.Clear();

    private static string Normalize(string workspacePath) => Path.GetFullPath(workspacePath);
}

/// <summary>
/// The session a call runs in and whether that is the workspace's main conversation, as decided by
/// <see cref="WorkspaceSessionRegistry.Resolve"/>.
/// </summary>
/// <param name="ResumeSessionId">The session to resume; null when the call starts its own.</param>
/// <param name="OnMainConversation">True when the call continues (or starts) the workspace's main conversation.</param>
public readonly record struct SessionSelection(string? ResumeSessionId, bool OnMainConversation);
