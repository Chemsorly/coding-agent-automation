using System.Net;
using NGitLab;
using Octokit;

namespace CodingAgent.Infrastructure.Resilience;

/// <summary>Tells a missing item from a failing provider when a provider read throws.</summary>
public static class ProviderReadErrorClassifier
{
    /// <summary>
    /// True when the provider answered that the item does not exist (404, or GitHub's 410 for a deleted issue). It says
    /// nothing about the provider's other items. False for every other failure, a failed token exchange included.
    /// </summary>
    public static bool IsItemMissing(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var status = exception switch
        {
            ApiException github => github.StatusCode,
            GitLabException gitlab => gitlab.StatusCode,
            // GitLabIssueProvider.GetIssueAsync wraps its 404.
            InvalidOperationException { InnerException: GitLabException gitlab } => gitlab.StatusCode,
            _ => (HttpStatusCode?)null,
        };
        return status is HttpStatusCode.NotFound or HttpStatusCode.Gone;
    }
}
