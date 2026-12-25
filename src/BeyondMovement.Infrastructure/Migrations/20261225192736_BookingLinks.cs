using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BookingLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BookingLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EventTypeUri = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    DeliveryType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ShowInApp = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookingLinks", x => x.Id);
                    table.CheckConstraint("CK_BookingLinks_DeliveryType", "\"DeliveryType\" IN ('Online', 'FaceToFace')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookingLinks_EventTypeUri",
                table: "BookingLinks",
                column: "EventTypeUri",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BookingLinks");
        }
    }
}
