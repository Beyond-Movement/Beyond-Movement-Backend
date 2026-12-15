using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ParentAccountsAndFollowUpCalls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AthleteProfileId",
                table: "Invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Role",
                table: "Invitations",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Athlete");

            migrationBuilder.CreateTable(
                name: "FollowUpRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CoachId = table.Column<Guid>(type: "uuid", nullable: false),
                    AthleteProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FollowUpRequests", x => x.Id);
                    table.CheckConstraint("CK_FollowUpRequests_AcceptedHasSession", "(\"Status\" = 'Accepted' AND \"SessionId\" IS NOT NULL) OR (\"Status\" <> 'Accepted' AND \"SessionId\" IS NULL)");
                    table.CheckConstraint("CK_FollowUpRequests_ResolvedConsistency", "(\"Status\" = 'Pending' AND \"ResolvedAtUtc\" IS NULL AND \"ResolvedByUserId\" IS NULL) OR (\"Status\" <> 'Pending' AND \"ResolvedAtUtc\" IS NOT NULL AND \"ResolvedByUserId\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_FollowUpRequests_AthleteProfiles_AthleteProfileId",
                        column: x => x.AthleteProfileId,
                        principalTable: "AthleteProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FollowUpRequests_Sessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "Sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ParentLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CoachId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    AthleteProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ParentLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ParentLinks_AthleteProfiles_AthleteProfileId",
                        column: x => x.AthleteProfileId,
                        principalTable: "AthleteProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_AthleteProfileId",
                table: "Invitations",
                column: "AthleteProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_FollowUpRequests_AthleteProfileId_RequestedStartUtc",
                table: "FollowUpRequests",
                columns: new[] { "AthleteProfileId", "RequestedStartUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_FollowUpRequests_CoachId_Status_RequestedStartUtc",
                table: "FollowUpRequests",
                columns: new[] { "CoachId", "Status", "RequestedStartUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_FollowUpRequests_OneRequestPerSession",
                table: "FollowUpRequests",
                column: "SessionId",
                unique: true,
                filter: "\"SessionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ParentLinks_AthleteProfileId",
                table: "ParentLinks",
                column: "AthleteProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_ParentLinks_ParentUserId_AthleteProfileId",
                table: "ParentLinks",
                columns: new[] { "ParentUserId", "AthleteProfileId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FollowUpRequests");

            migrationBuilder.DropTable(
                name: "ParentLinks");

            migrationBuilder.DropIndex(
                name: "IX_Invitations_AthleteProfileId",
                table: "Invitations");

            migrationBuilder.DropColumn(
                name: "AthleteProfileId",
                table: "Invitations");

            migrationBuilder.DropColumn(
                name: "Role",
                table: "Invitations");
        }
    }
}
