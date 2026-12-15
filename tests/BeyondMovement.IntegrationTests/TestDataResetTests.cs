using BeyondMovement.Api.Operations;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Packages.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: these tests delete nearly everything in it.</summary>
public sealed class TestDataResetApiFactory : FinanceSummaryApiFactory;

/// <summary>
/// The go-live clean-up: everything but the coach's account, her texts, her package catalogue and
/// the sports goes. Seeded by <see cref="FinanceSummaryApiFactory"/>: athletes, purchases,
/// payments, expenses, and another coach with athletes and packages of their own.
/// </summary>
public sealed class TestDataResetTests(TestDataResetApiFactory factory) : IClassFixture<TestDataResetApiFactory>
{
    private async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> RunAsync(bool apply, string? keep = ApiFactory.AdminEmail, string? confirm = TestDataReset.ConfirmPhrase)
    {
        var configured = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Reset:KeepAdminEmail"] = keep,
                ["Reset:Confirm"] = confirm,
            })));
        return OperatorCommands.RunAsync(
            apply ? OperatorCommands.ResetTestData : OperatorCommands.ResetTestDataDryRun, configured.Services);
    }

    private Task<(int Users, int Athletes, int Purchases, int Expenses)> CountsAsync() =>
        QueryAsync(async db => (
            await db.Users.CountAsync(),
            await db.AthleteProfiles.CountAsync(),
            await db.PackagePurchases.CountAsync(),
            await db.Expenses.CountAsync()));

    [Fact]
    public async Task It_keeps_the_coach_her_texts_and_her_catalogue_and_deletes_the_rest()
    {
        // One test, not two: the order of tests is not guaranteed, and this one empties the
        // database. First, every way of not saying exactly what to do changes nothing.
        var before = await CountsAsync();
        Assert.True(before.Athletes > 0 && before.Purchases > 0 && before.Expenses > 0);

        Assert.Equal(0, await RunAsync(apply: false));
        Assert.Equal(2, await RunAsync(apply: true, confirm: null));
        Assert.Equal(2, await RunAsync(apply: true, confirm: "yes"));
        Assert.Equal(2, await RunAsync(apply: true, keep: null));
        Assert.Equal(2, await RunAsync(apply: true, keep: "nobody@beyondmovement.test"));

        Assert.Equal(before, await CountsAsync());

        var admin = await QueryAsync(db => db.Users.SingleAsync(x => x.Email == ApiFactory.AdminEmail));
        await QueryAsync(async db =>
        {
            db.Quotes.Add(Quote.Write(admin.CoachId, "Keep me", null, "An answer", null, DateTime.UtcNow));
            db.Quotes.Add(Quote.Write(Guid.NewGuid(), "Someone else's", null, null, null, DateTime.UtcNow));
            db.Announcements.Add(Announcement.Post(admin.CoachId, "Testing", DateTime.UtcNow.AddHours(1), DateTime.UtcNow));
            db.PackageOptions.Add(PackageOption.Create(
                Guid.NewGuid(), "Another coach's package", 4, 100_000, [], DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });
        var catalogue = await QueryAsync(db => db.PackageOptions.CountAsync(x => x.CoachId == admin.CoachId));
        Assert.True(catalogue > 0);
        var sports = await QueryAsync(db => db.Sports.CountAsync());
        Assert.True(await QueryAsync(db => db.PackageOptions.AnyAsync(x => x.CoachId != admin.CoachId)));

        Assert.Equal(0, await RunAsync(apply: true));

        var users = await QueryAsync(db => db.Users.Select(x => new { x.Email, x.Role }).ToListAsync());
        var only = Assert.Single(users);
        Assert.Equal(ApiFactory.AdminEmail, only.Email);
        Assert.Equal(UserRole.Admin, only.Role);

        Assert.Equal((1, 0, 0, 0), await CountsAsync());
        Assert.Equal(0, await QueryAsync(db => db.PurchasedPackages.CountAsync()));
        Assert.Equal(0, await QueryAsync(db => db.Announcements.CountAsync()));
        Assert.Equal(0, await QueryAsync(db => db.Notifications.CountAsync()));

        var quote = await QueryAsync(db => db.Quotes.SingleAsync());
        Assert.Equal(("Keep me", "An answer"), (quote.Text, quote.Answer));
        Assert.Equal(catalogue, await QueryAsync(db => db.PackageOptions.CountAsync()));
        Assert.Equal(sports, await QueryAsync(db => db.Sports.CountAsync()));

        // Running it again on a clean database changes nothing and still succeeds.
        Assert.Equal(0, await RunAsync(apply: true));
        Assert.Single(await QueryAsync(db => db.Users.ToListAsync()));
    }
}
