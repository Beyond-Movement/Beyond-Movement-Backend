using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SessionDeductionPending : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "DeductionPending",
                table: "Sessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "UX_Sessions_OneDeductionPendingPerAthlete",
                table: "Sessions",
                column: "AthleteProfileId",
                unique: true,
                filter: "\"DeductionPending\"");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Sessions_DeductionPending",
                table: "Sessions",
                sql: "NOT \"DeductionPending\" OR (\"ConsumedSessionCount\" = 0 AND \"PackageId\" IS NULL AND \"Status\" IN ('Attended', 'NoShow'))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Sessions_OneDeductionPendingPerAthlete",
                table: "Sessions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Sessions_DeductionPending",
                table: "Sessions");

            migrationBuilder.DropColumn(
                name: "DeductionPending",
                table: "Sessions");
        }
    }
}
