using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Inputs for <see cref="Services.PullRequestFinalizationService.WriteBrainInboxAsync"/> (S107 parameter object).
/// </summary>
public sealed record BrainInboxWriteRequest(
    PipelineRun Run,
    IBrainSyncService BrainSync,
    IRepositoryProvider BrainProvider,
    PipelineConfiguration Config,
    bool IsDraft,
    string? CandidatesText,
    IReadOnlyDictionary<string, string> Secrets,
    Action<string> EmitOutputLine);
