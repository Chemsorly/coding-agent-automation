using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CodingAgent.Infrastructure.Persistence.Persistence.Migrations;

/// <summary>
/// Backfills <c>PipelineRuns.Outcome</c> for terminal rows written before outcomes were stored
/// (<c>20261212073942_AddPipelineRunOutcome</c> added the column without a data step).
/// <para>
/// The Runs page filters history by the stored outcome, while its badge falls back to
/// <c>FinalStep</c> when the outcome is null. Without this backfill a run that finished before
/// outcomes existed shows under "All" but disappears from the Completed, Failed and Cancelled tabs.
/// </para>
/// <para>
/// The mapping follows <c>RunOutcomeResolver</c> as far as the stored columns (<c>FinalStep</c> and
/// <c>PullRequestUrl</c>) allow. Each value is in the same outcome group the row's <c>FinalStep</c>
/// badge already showed, so tabs and badges agree. It is lossy: a retry-exhausted draft PR, a timeout
/// and a requeued run cannot be told apart and all become <c>Failed</c>; a historical not-ready or
/// won't-do run keeps its final step's outcome (Completed becomes Succeeded) rather than
/// <c>NeedsRefinement</c> or <c>WontDo</c>.
/// </para>
/// </summary>
public partial class _20261213112558_BackfillPipelineRunOutcome : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Values are built from the enums so they cannot drift from the stored ordinals.
        migrationBuilder.Sql($"""
            UPDATE "PipelineRuns"
            SET "Outcome" = CASE
                WHEN "FinalStep" IN ({(int)PipelineStep.Completed}, {(int)PipelineStep.PrMerged})
                     AND "PullRequestUrl" IS NOT NULL
                     AND "PullRequestUrl" <> ''
                    THEN {(int)RunOutcome.PrCreated}
                WHEN "FinalStep" IN ({(int)PipelineStep.Completed}, {(int)PipelineStep.PrMerged})
                    THEN {(int)RunOutcome.Succeeded}
                WHEN "FinalStep" = {(int)PipelineStep.Failed}
                    THEN {(int)RunOutcome.Failed}
                WHEN "FinalStep" IN ({(int)PipelineStep.Cancelled}, {(int)PipelineStep.PrClosed})
                    THEN {(int)RunOutcome.Cancelled}
                WHEN "FinalStep" = {(int)PipelineStep.ConflictRestart}
                    THEN {(int)RunOutcome.ConflictRestart}
            END
            WHERE "Outcome" IS NULL
              AND "FinalStep" IN ({(int)PipelineStep.Completed}, {(int)PipelineStep.Failed},
                                  {(int)PipelineStep.Cancelled}, {(int)PipelineStep.ConflictRestart},
                                  {(int)PipelineStep.PrMerged}, {(int)PipelineStep.PrClosed});
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Intentionally does not restore nulls: a backfilled value cannot be told apart from one
        // RunOutcomeResolver wrote for the same FinalStep and PullRequestUrl, so clearing them would
        // erase real outcomes. Reverting this migration leaves the backfilled values in place.
    }
}
