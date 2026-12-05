using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Users.Email and Invitations.Email are unique by exact match, so the database itself refuses
/// anything but lower case. Without that, a write that skipped the domain's normalisation could
/// store a second account for the same inbox.
/// </summary>
public sealed class EmailCaseConstraintTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<PostgresException> UpdateRejectedAsync(Func<AppDbContext, Task> update)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await Assert.ThrowsAsync<PostgresException>(() => update(db));
    }

    [Fact]
    public async Task A_mixed_case_user_email_is_refused()
    {
        var error = await UpdateRejectedAsync(db => db.Users
            .Where(u => u.Role == UserRole.Admin)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, "Admin@BeyondMovement.Test")));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("CK_Users_EmailLowerCase", error.ConstraintName);
    }

    [Fact]
    public async Task A_mixed_case_invitation_email_is_refused()
    {
        var error = await UpdateRejectedAsync(db => db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "Invitations" ("Id", "Email", "CodeHash", "Status", "CoachId", "CreatedByUserId",
                                       "CreatedAtUtc", "ExpiresAtUtc", "SendCount", "UpdatedAtUtc")
            VALUES (gen_random_uuid(), 'Athlete@Example.com', 'hash', 'Pending', gen_random_uuid(),
                    gen_random_uuid(), now(), now() + interval '1 day', 1, now())
            """));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("CK_Invitations_EmailLowerCase", error.ConstraintName);
    }
}
