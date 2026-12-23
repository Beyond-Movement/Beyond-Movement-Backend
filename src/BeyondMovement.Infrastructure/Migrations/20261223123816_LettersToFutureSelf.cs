using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LettersToFutureSelf : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Letters",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CoachId = table.Column<Guid>(type: "uuid", nullable: false),
                    AthleteUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Year = table.Column<int>(type: "integer", nullable: false),
                    Body = table.Column<string>(type: "character varying(20000)", maxLength: 20000, nullable: false),
                    PhotoKeys = table.Column<List<string>>(type: "text[]", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SealedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OpensAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DemoClock = table.Column<bool>(type: "boolean", nullable: false),
                    FirstOpenedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Letters", x => x.Id);
                    table.CheckConstraint("CK_Letters_Photos", "cardinality(\"PhotoKeys\") <= 5");
                    table.CheckConstraint("CK_Letters_SealedConsistency", "(\"Status\" = 'Draft' AND \"SealedAtUtc\" IS NULL AND \"OpensAtUtc\" IS NULL) OR (\"Status\" = 'Sealed' AND \"SealedAtUtc\" IS NOT NULL AND \"OpensAtUtc\" IS NOT NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Letters_AthleteUserId_Year",
                table: "Letters",
                columns: new[] { "AthleteUserId", "Year" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Letters_CoachId_Year",
                table: "Letters",
                columns: new[] { "CoachId", "Year" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Letters");
        }
    }
}
