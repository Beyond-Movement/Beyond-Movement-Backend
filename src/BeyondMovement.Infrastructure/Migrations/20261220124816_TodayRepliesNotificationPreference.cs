using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TodayRepliesNotificationPreference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "TodayRepliesEnabled",
                table: "NotificationPreferences",
                type: "boolean",
                nullable: false,
                // Existing users start with it on, like a user who never saved preferences.
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TodayRepliesEnabled",
                table: "NotificationPreferences");
        }
    }
}
