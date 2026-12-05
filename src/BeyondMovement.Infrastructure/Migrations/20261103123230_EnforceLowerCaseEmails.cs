using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BeyondMovement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class EnforceLowerCaseEmails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rows written before the domain normalised addresses could hold capitals, and the
            // constraints below would refuse to be added over them. Lower-case them first. Two
            // accounts that differ only by case would now collide on the unique index; that fails
            // the whole migration (it runs in one transaction) and leaves the data untouched, which
            // is right - choosing which account survives is a human decision.
            migrationBuilder.Sql(
                "UPDATE \"Users\" SET \"Email\" = lower(\"Email\") WHERE \"Email\" <> lower(\"Email\");");

            migrationBuilder.Sql(
                "UPDATE \"Invitations\" SET \"Email\" = lower(\"Email\") WHERE \"Email\" <> lower(\"Email\");");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Users_EmailLowerCase",
                table: "Users",
                sql: "\"Email\" = lower(\"Email\")");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Invitations_EmailLowerCase",
                table: "Invitations",
                sql: "\"Email\" = lower(\"Email\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Users_EmailLowerCase",
                table: "Users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Invitations_EmailLowerCase",
                table: "Invitations");
        }
    }
}
