using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CodingAgent.Infrastructure.Persistence.Persistence.Migrations;

/// <summary>
/// Spec 062: the project that owns a connection; null is a global one, which every stored row stays. No foreign key: an
/// API replica of the previous release deletes projects without knowing the column.
/// </summary>
public partial class _20261225120000_AddProviderConfigProject : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ProjectId",
            table: "ProviderConfigs",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ProjectId",
            table: "ProviderConfigs");
    }
}
