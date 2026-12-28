using System.Diagnostics.CodeAnalysis;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Agent.Executors;

/// <summary>
/// Masks the secrets a consolidation run knows in the text its agents wrote, before that text leaves the pod: output
/// lines, the issues of a refactoring scan, the files a brain review pushes and the reported result.
/// <see cref="SecretMasker"/> matches exact values, so it runs before text is sanitized or cut.
/// </summary>
internal static class ConsolidationSecretMasking
{
    /// <summary>The credentials of the run's MCP servers plus the secrets of the project and the repository.</summary>
    public static IReadOnlyDictionary<string, string> SecretsOf(ConsolidationJobMessage job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return TriageSecretMasking.RunSecrets(TriageSecretMasking.McpSecrets(job.McpServers), job.AgentSecrets);
    }

    /// <summary>
    /// The secrets whose value is in none of <paramref name="contents"/>. A brain file is masked with these only: a value
    /// the brain already contains, such as a short everyday word, would otherwise rewrite lines the run never touched.
    /// </summary>
    public static IReadOnlyDictionary<string, string> NotIn(
        IReadOnlyDictionary<string, string> secrets, IEnumerable<string?> contents)
    {
        var known = contents.OfType<string>().ToList();
        return secrets
            .Where(s => s.Value.Length > 0 && !known.Any(content => content.Contains(s.Value, StringComparison.Ordinal)))
            .ToDictionary(StringComparer.Ordinal);
    }

    public static RefactoringProposal Mask(RefactoringProposal proposal, IReadOnlyDictionary<string, string> secrets) =>
        proposal with
        {
            Title = Text(proposal.Title, secrets),
            AffectedFiles = Texts(proposal.AffectedFiles, secrets),
            Description = Text(proposal.Description, secrets),
            Rationale = Text(proposal.Rationale, secrets),
            Prerequisites = Texts(proposal.Prerequisites, secrets),
            EstimatedEffort = Text(proposal.EstimatedEffort, secrets),
            RiskLevel = Text(proposal.RiskLevel, secrets),
            Technique = Text(proposal.Technique, secrets),
            Category = Text(proposal.Category, secrets),
            Evidence = Text(proposal.Evidence, secrets),
            ScopeQuery = Text(proposal.ScopeQuery, secrets),
            EvidenceSources = Texts(proposal.EvidenceSources, secrets),
            AcceptanceCriteria = Texts(proposal.AcceptanceCriteria, secrets)
        };

    public static ConsolidationJobResult Mask(ConsolidationJobResult result, IReadOnlyDictionary<string, string> secrets) =>
        result with
        {
            Summary = Text(result.Summary, secrets),
            ErrorMessage = Text(result.ErrorMessage, secrets),
            CreatedIssues = result.CreatedIssues is { } issues ? Issues(issues, secrets) : null,
            ScanOutcome = result.ScanOutcome is { } scan
                ? scan with
                {
                    Detectors = scan.Detectors.Select(d => d with { Name = Text(d.Name, secrets) }).ToList(),
                    CreatedIssues = Issues(scan.CreatedIssues, secrets),
                    DroppedProposals = Notes(scan.DroppedProposals, secrets),
                    UnfiledProposals = Notes(scan.UnfiledProposals, secrets)
                }
                : null,
            BrainOutcome = result.BrainOutcome is { } brain ? Outcome(brain, secrets) : null,
            ProviderFailure = result.ProviderFailure is { } failure
                ? failure with { Detail = Text(failure.Detail, secrets) }
                : null
        };

    private static BrainConsolidationOutcome Outcome(BrainConsolidationOutcome brain, IReadOnlyDictionary<string, string> secrets) =>
        brain with
        {
            Lines = brain.Lines.Select(l => l with
            {
                Action = Text(l.Action, secrets), Scope = Text(l.Scope, secrets), File = Text(l.File, secrets), Text = Text(l.Text, secrets)
            }).ToList(),
            Checks = brain.Checks.Select(c => c with
            {
                Cause = Text(c.Cause, secrets), Repositories = Texts(c.Repositories, secrets), SuggestedHome = Text(c.SuggestedHome, secrets)
            }).ToList(),
            FlakyTests = brain.FlakyTests.Select(t => t with
            {
                Name = Text(t.Name, secrets), Repositories = Texts(t.Repositories, secrets)
            }).ToList()
        };

    private static List<CreatedIssueInfo> Issues(IReadOnlyList<CreatedIssueInfo> issues, IReadOnlyDictionary<string, string> secrets) =>
        issues.Select(i => i with { Title = Text(i.Title, secrets), Category = Text(i.Category, secrets) }).ToList();

    private static List<RefactoringProposalNote> Notes(IReadOnlyList<RefactoringProposalNote> notes, IReadOnlyDictionary<string, string> secrets) =>
        notes.Select(n => n with
        {
            Title = Text(n.Title, secrets), Category = Text(n.Category, secrets), Reason = Text(n.Reason, secrets)
        }).ToList();

    // An agent wrote these values as JSON, so an entry can be null although the type says otherwise.
    [return: NotNullIfNotNull(nameof(texts))]
    private static List<string>? Texts(IReadOnlyList<string>? texts, IReadOnlyDictionary<string, string> secrets) =>
        texts?.Select(t => Text(t, secrets)).ToList();

    [return: NotNullIfNotNull(nameof(text))]
    private static string? Text(string? text, IReadOnlyDictionary<string, string> secrets) =>
        text is null ? null : SecretMasker.Mask(text, secrets);
}
