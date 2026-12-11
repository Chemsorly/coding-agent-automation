using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Ui;

/// <summary>
/// What the UI calls a provider config of each kind, matching Settings → Connections: an issue tracker, a repository,
/// a CI connection. Buttons, form titles and messages use these so they read like the tree.
/// </summary>
public static class ConnectionNames
{
    /// <summary>The kind's name in a sentence, lower case: "issue tracker", "repository", "CI connection".</summary>
    public static string Of(ProviderKind kind) => kind switch
    {
        ProviderKind.Issue => "issue tracker",
        ProviderKind.Repository => "repository",
        ProviderKind.Pipeline => "CI connection",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>The kind's name at the start of a sentence: "Issue tracker", "Repository", "CI connection".</summary>
    public static string Capitalized(ProviderKind kind)
    {
        var name = Of(kind);
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
