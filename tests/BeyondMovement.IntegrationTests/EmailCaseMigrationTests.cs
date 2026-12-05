using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// The lower-case email constraints run against rows the previous build could have written with
/// capitals, not against an empty table where any migration passes. Each test gets its own
/// database, stopped at the migration before this one, seeded in the old shape, then brought forward.
/// </summary>
public sealed class EmailCaseMigrationTests : IAsyncLifetime
{
    private const string PreviousMigration = "20260928151741_AddSportsCatalogue";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16").Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private AppDbContext NewContext(string database)
    {
        var connection = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = database };
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection.ToString()).Options);
    }

    private static Task MigrateToAsync(AppDbContext db, string? target = null) =>
        db.GetService<IMigrator>().MigrateAsync(target);

    /// <summary>Writes a user, then overwrites its email with raw SQL - the way older code could store it.</summary>
    private static async Task<Guid> LegacyUserAsync(AppDbContext db, string storedEmail)
    {
        var user = User.CreateAdmin(storedEmail.ToLowerInvariant(), "Legacy User", "hash", DateTime.UtcNow);
        db.Users.Add(user);
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlAsync($"""UPDATE "Users" SET "Email" = {storedEmail} WHERE "Id" = {user.Id}""");
        return user.Id;
    }

    private static Task<string> EmailOfAsync(AppDbContext db, Guid id) =>
        db.Database.SqlQuery<string>($"""SELECT "Email" AS "Value" FROM "Users" WHERE "Id" = {id}""").SingleAsync();

    [Fact]
    public async Task Existing_mixed_case_emails_are_lower_cased_before_the_constraints_apply()
    {
        await using var db = NewContext("email_case_upgrade");
        await MigrateToAsync(db, PreviousMigration);

        var mixed = await LegacyUserAsync(db, "Coach.Lilly@Example.COM");
        var lower = await LegacyUserAsync(db, "already@example.com");

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "Invitations" ("Id", "Email", "CodeHash", "Status", "CoachId", "CreatedByUserId",
                                       "CreatedAtUtc", "ExpiresAtUtc", "SendCount", "UpdatedAtUtc")
            VALUES (gen_random_uuid(), 'New.Athlete@Example.com', 'legacy-hash', 'Pending', gen_random_uuid(),
                    gen_random_uuid(), now(), now() + interval '1 day', 1, now())
            """);

        await MigrateToAsync(db);

        Assert.Equal("coach.lilly@example.com", await EmailOfAsync(db, mixed));
        Assert.Equal("already@example.com", await EmailOfAsync(db, lower));
        Assert.Equal("new.athlete@example.com",
            await db.Database.SqlQuery<string>($"""SELECT "Email" AS "Value" FROM "Invitations" WHERE "CodeHash" = 'legacy-hash'""").SingleAsync());
    }

    [Fact]
    public async Task Two_accounts_differing_only_by_case_stop_the_migration_and_change_nothing()
    {
        await using var db = NewContext("email_case_collision");
        await MigrateToAsync(db, PreviousMigration);

        var upper = await LegacyUserAsync(db, "Twin@Example.com");
        var lower = await LegacyUserAsync(db, "twin@example.com");

        await Assert.ThrowsAsync<PostgresException>(() => MigrateToAsync(db));

        // Choosing which account survives is a human decision; the migration leaves both as they were.
        Assert.Equal("Twin@Example.com", await EmailOfAsync(db, upper));
        Assert.Equal("twin@example.com", await EmailOfAsync(db, lower));
        Assert.DoesNotContain("20261103123230_EnforceLowerCaseEmails", await db.Database.GetAppliedMigrationsAsync());
    }
}
