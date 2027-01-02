using Microsoft.EntityFrameworkCore.Migrations;
using Quartz;

#nullable disable

namespace TelegramGroupsAdmin.Data.Migrations;

/// <inheritdoc />
public partial class _20270102005203_MoveQuartzTablesToOfficialPackage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.MoveQuartzTablesFromAppAny(tables =>
        {
            tables.Schema = "quartz";
            tables.TablePrefix = "qrtz_";
        });

        // Columns newer than Quartz 4.9, which the move does not add
        migrationBuilder.AddColumn<string>(
            name: "requested_by",
            schema: "quartz",
            table: "qrtz_execution_history",
            type: "varchar(200)",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "items",
            schema: "quartz",
            table: "qrtz_execution_history",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "item_count",
            schema: "quartz",
            table: "qrtz_execution_history",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "failed_item_count",
            schema: "quartz",
            table: "qrtz_execution_history",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The move is one way. Undoing it would drop the repairs it makes to the AppAny tables.
    }
}
