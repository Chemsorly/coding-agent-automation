namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Discriminates between pipeline run types: implementation, review, decomposition phases, and consolidation.
/// </summary>
public enum PipelineRunType
{
    /// <summary>Standard issue → implementation → PR workflow.</summary>
    Implementation,

    /// <summary>PR → code review → review comment workflow.</summary>
    Review,

    /// <summary>Epic decomposition Phase 1 — explore codebase and produce validated plan.</summary>
    DecompositionAnalysis,

    /// <summary>Epic decomposition Phase 2 — create implementation-ready sub-issues from approved plan.</summary>
    Decomposition,

    /// <summary>Brain consolidation, refactoring detection, or harness suggestion run.</summary>
    Consolidation,

    /// <summary>Triage — investigate a reported problem, report a root cause analysis and propose fix issues as drafts.</summary>
    Triage,

    /// <summary>PR → requested changes → commits on the PR's branch.</summary>
    Rework,

    /// <summary>Epic review, phase 3 of the epic flow: all sub-issues are closed; compare the epic's goals with the code.</summary>
    EpicReview
}
