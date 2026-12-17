using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CancelledPurchases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PackagePurchases_PaidConsistency",
                table: "PackagePurchases");

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAtUtc",
                table: "PackagePurchases",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CancelledByUserId",
                table: "PackagePurchases",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PackagePurchases_PaidConsistency",
                table: "PackagePurchases",
                sql: "(\"Status\" = 'Paid' AND \"PaidAtUtc\" IS NOT NULL AND \"PurchasedPackageId\" IS NOT NULL AND \"CancelledAtUtc\" IS NULL) OR (\"Status\" = 'Pending' AND \"PaidAtUtc\" IS NULL AND \"PurchasedPackageId\" IS NULL AND \"CancelledAtUtc\" IS NULL) OR (\"Status\" = 'Cancelled' AND \"PaidAtUtc\" IS NULL AND \"PurchasedPackageId\" IS NULL AND \"CancelledAtUtc\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PackagePurchases_PaidConsistency",
                table: "PackagePurchases");

            migrationBuilder.DropColumn(
                name: "CancelledAtUtc",
                table: "PackagePurchases");

            migrationBuilder.DropColumn(
                name: "CancelledByUserId",
                table: "PackagePurchases");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PackagePurchases_PaidConsistency",
                table: "PackagePurchases",
                sql: "(\"Status\" = 'Paid' AND \"PaidAtUtc\" IS NOT NULL AND \"PurchasedPackageId\" IS NOT NULL) OR (\"Status\" = 'Pending' AND \"PaidAtUtc\" IS NULL AND \"PurchasedPackageId\" IS NULL)");
        }
    }
}
