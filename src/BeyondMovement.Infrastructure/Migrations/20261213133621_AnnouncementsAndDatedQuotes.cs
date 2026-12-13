using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AnnouncementsAndDatedQuotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Quotes_CoachId",
                table: "Quotes");

            migrationBuilder.AddColumn<DateOnly>(
                name: "ShowOn",
                table: "Quotes",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Announcements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CoachId = table.Column<Guid>(type: "uuid", nullable: false),
                    Text = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Announcements", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Quotes_CoachId_ShowOn",
                table: "Quotes",
                columns: new[] { "CoachId", "ShowOn" });

            migrationBuilder.CreateIndex(
                name: "IX_Announcements_CoachId_ExpiresAtUtc",
                table: "Announcements",
                columns: new[] { "CoachId", "ExpiresAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Announcements");

            migrationBuilder.DropIndex(
                name: "IX_Quotes_CoachId_ShowOn",
                table: "Quotes");

            migrationBuilder.DropColumn(
                name: "ShowOn",
                table: "Quotes");

            migrationBuilder.CreateIndex(
                name: "IX_Quotes_CoachId",
                table: "Quotes",
                column: "CoachId");
        }
    }
}
