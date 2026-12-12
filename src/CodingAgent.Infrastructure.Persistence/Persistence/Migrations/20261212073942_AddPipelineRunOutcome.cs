using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CodingAgent.Infrastructure.Persistence.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261212073942_AddPipelineRunOutcome : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Outcome",
            table: "PipelineRuns",
            type: "integer",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_PipelineRuns_Outcome_CompletedAt",
            table: "PipelineRuns",
            columns: new[] { "Outcome", "CompletedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_PipelineRuns_Outcome_CompletedAt",
            table: "PipelineRuns");

        migrationBuilder.DropColumn(
            name: "Outcome",
            table: "PipelineRuns");
    }
}
