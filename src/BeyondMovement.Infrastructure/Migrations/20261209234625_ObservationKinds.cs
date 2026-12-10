using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ObservationKinds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ObservationKind",
                table: "Sessions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "ObservationRequests",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Match");

            // Every observation so far was a match: the online kind did not exist yet.
            migrationBuilder.Sql(
                """UPDATE "Sessions" SET "ObservationKind" = 'Match' WHERE "DeliveryType" = 'Observation';""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ObservationKind",
                table: "Sessions");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "ObservationRequests");
        }
    }
}
