using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TrackWhoChangedSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChangedBy",
                table: "SchedulingChanges",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Unknown");

            migrationBuilder.AddColumn<bool>(
                name: "Late",
                table: "SchedulingChanges",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ViaApp",
                table: "SchedulingChanges",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Changes made since notifications went live already record who made them, and every
            // one of those was made in the app. Credit them, so the counters start with history.
            migrationBuilder.Sql("""
                UPDATE "SchedulingChanges" c
                SET "ChangedBy" = CASE u."Role" WHEN 'Athlete' THEN 'Athlete' ELSE 'Coach' END,
                    "ViaApp" = TRUE
                FROM "Users" u
                WHERE c."InitiatedByUserId" = u."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChangedBy",
                table: "SchedulingChanges");

            migrationBuilder.DropColumn(
                name: "Late",
                table: "SchedulingChanges");

            migrationBuilder.DropColumn(
                name: "ViaApp",
                table: "SchedulingChanges");
        }
    }
}
