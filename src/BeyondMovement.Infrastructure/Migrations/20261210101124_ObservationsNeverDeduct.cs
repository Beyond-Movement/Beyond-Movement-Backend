using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ObservationsNeverDeduct : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Observations never deduct. Only those still to happen change: one already resolved
            // keeps the record of what it consumed at the time.
            migrationBuilder.Sql(
                """UPDATE "Sessions" SET "ObservationDeductsSession" = FALSE WHERE "DeliveryType" = 'Observation' AND "Status" = 'Scheduled';""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
