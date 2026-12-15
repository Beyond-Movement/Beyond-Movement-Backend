using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BeyondMovement.Api.Operations;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: the import writes packages and sessions.</summary>
public sealed class HistoryImportApiFactory : PurchaseApiFactory;

/// <summary>
/// The one-off import of athletes' records from before the app: history only, never in the coach's
/// hours, reports or Finance; matched by email to athletes who have signed up; safe to run twice.
/// </summary>
public sealed class HistoryImportTests(HistoryImportApiFactory factory) : IClassFixture<HistoryImportApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> RunAsync(object data, bool apply, string? confirm = HistoryImport.ConfirmPhrase)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, Json)));
        var configured = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Import:Data"] = encoded,
                ["Import:Confirm"] = confirm,
            })));
        return OperatorCommands.RunAsync(apply ? OperatorCommands.ImportHistory : OperatorCommands.ImportHistoryDryRun,
            configured.Services);
    }

    private async Task<HttpClient> AdminAsync()
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("accessToken").GetString());
        return client;
    }

    [Fact]
    public async Task History_is_imported_once_and_never_counts_in_hours_reports_or_finance()
    {
        var coachId = await QueryAsync(db => db.Users.Where(x => x.Email == ApiFactory.AdminEmail).Select(x => x.CoachId).SingleAsync());
        await QueryAsync(async db =>
        {
            db.PackageOptions.Add(PackageOption.Create(coachId, "Basic", 4, 400_000, [], DateTime.UtcNow));
            db.PackageOptions.Add(PackageOption.Create(coachId, "Beyond", 8, 700_000, [], DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });
        var (layla, laylaEmail) = await factory.NewAthleteAsync();
        var (rouqaia, rouqaiaEmail) = await factory.NewAthleteAsync();
        var laylaProfile = await QueryAsync(db => db.AthleteProfiles.Where(x => x.UserId == layla).Select(x => x.Id).SingleAsync());
        var rouqaiaProfile = await QueryAsync(db => db.AthleteProfiles.Where(x => x.UserId == rouqaia).Select(x => x.Id).SingleAsync());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var data = new
        {
            athletes = new object[]
            {
                new
                {
                    name = "Layla", email = laylaEmail.ToUpperInvariant(),
                    history = new[] { new { type = "BEYOND", count = 2 } },
                    current = new
                    {
                        type = "beyond", paidOn = today.AddDays(-20), sponsored = false,
                        sessions = new[]
                        {
                            new { date = today.AddDays(-15), type = "Online" },
                            new { date = today.AddDays(-8), type = "FaceToFace" },
                            new { date = today.AddDays(-1), type = "Online" }
                        }
                    }
                },
                new { name = "Rouqaia", email = rouqaiaEmail, history = Array.Empty<object>(),
                      current = new { type = "Beyond", paidOn = (DateOnly?)null, sponsored = true, sessions = Array.Empty<object>() } },
                new { name = "Not signed up", email = "nobody.yet@nowhere.test", history = Array.Empty<object>(), current = (object?)null }
            }
        };

        var admin = await AdminAsync();
        var dashboardBefore = await admin.GetStringAsync("/api/v1/dashboard/admin?period=AllTime");
        var financeBefore = await admin.GetStringAsync("/api/v1/finance/summary?period=AllTime");

        // The dry run and a run without the confirmation change nothing.
        Assert.Equal(0, await RunAsync(data, apply: false));
        Assert.Equal(2, await RunAsync(data, apply: true, confirm: null));
        Assert.False(await QueryAsync(db => db.PurchasedPackages.AnyAsync(x => x.AthleteProfileId == laylaProfile)));

        Assert.Equal(0, await RunAsync(data, apply: true));

        // Layla: two finished Beyond packages, and the current one with three sessions used.
        var packages = await QueryAsync(db => db.PurchasedPackages.AsNoTracking()
            .Where(x => x.AthleteProfileId == laylaProfile).OrderBy(x => x.StartDate).ToListAsync());
        Assert.Equal(3, packages.Count);
        Assert.All(packages, x => { Assert.True(x.Imported); Assert.Equal(0, x.PricePaidMinor); Assert.Equal("Beyond", x.Name); });
        Assert.All(packages.Take(2), x => { Assert.Equal(PurchasedPackageStatus.Completed, x.Status); Assert.Equal(8, x.UsedSessions); });
        var current = packages[2];
        Assert.Equal(PurchasedPackageStatus.Active, current.Status);
        Assert.Equal((8, 3), (current.TotalSessions, current.UsedSessions));
        Assert.Equal(today.AddDays(-20), current.StartDate);

        var sessions = await QueryAsync(db => db.Sessions.AsNoTracking()
            .Where(x => x.AthleteProfileId == laylaProfile).OrderBy(x => x.ScheduledStartUtc).ToListAsync());
        Assert.Equal(3, sessions.Count);
        Assert.All(sessions, x =>
        {
            Assert.True(x.Imported);
            Assert.Equal(SessionStatus.Attended, x.Status);
            Assert.Equal(current.Id, x.PackageId);
        });
        Assert.Equal([1, 2, 3], sessions.Select(x => x.ConsumedPackagePosition!.Value).ToArray());
        Assert.Equal(DeliveryType.FaceToFace, sessions[1].DeliveryType);

        // Rouqaia: a sponsored Beyond package, unpaid and unused.
        var sponsored = await QueryAsync(db => db.PurchasedPackages.AsNoTracking().SingleAsync(x => x.AthleteProfileId == rouqaiaProfile));
        Assert.Equal(("Beyond", 0L, 0, PurchasedPackageStatus.Active), (sponsored.Name, sponsored.PricePaidMinor, sponsored.UsedSessions, sponsored.Status));
        Assert.StartsWith("Sponsored", sponsored.Notes);

        // The coach's hours and money are exactly as before.
        Assert.Equal(dashboardBefore, await admin.GetStringAsync("/api/v1/dashboard/admin?period=AllTime"));
        Assert.Equal(financeBefore, await admin.GetStringAsync("/api/v1/finance/summary?period=AllTime"));

        // A second run adds nothing.
        var counts = await QueryAsync(async db => (await db.PurchasedPackages.CountAsync(), await db.Sessions.CountAsync()));
        Assert.Equal(0, await RunAsync(data, apply: true));
        Assert.Equal(counts, await QueryAsync(async db => (await db.PurchasedPackages.CountAsync(), await db.Sessions.CountAsync())));
    }

    [Fact]
    public async Task A_row_that_does_not_fit_stops_the_whole_import()
    {
        var (athlete, email) = await factory.NewAthleteAsync();
        var profile = await QueryAsync(db => db.AthleteProfiles.Where(x => x.UserId == athlete).Select(x => x.Id).SingleAsync());
        var data = new
        {
            athletes = new[]
            {
                new { name = "Wrong type", email, history = new[] { new { type = "Gold", count = 1 } }, current = (object?)null }
            }
        };

        Assert.Equal(3, await RunAsync(data, apply: false));
        Assert.Equal(3, await RunAsync(data, apply: true));
        Assert.False(await QueryAsync(db => db.PurchasedPackages.AnyAsync(x => x.AthleteProfileId == profile)));
    }

    [Fact]
    public async Task Parents_are_set_up_without_any_email_and_only_once()
    {
        var (athlete, athleteEmail) = await factory.NewAthleteAsync();
        var (other, otherEmail) = await factory.NewAthleteAsync();
        var profile = await QueryAsync(db => db.AthleteProfiles.Where(x => x.UserId == athlete).Select(x => x.Id).SingleAsync());
        int Emails() { using var scope = factory.Services.CreateScope(); return scope.ServiceProvider.GetRequiredService<TestEmailOutbox>().Messages.Count; }
        var sentBefore = Emails();

        var data = new
        {
            athletes = new object[]
            {
                new { name = "With parent", email = athleteEmail, history = Array.Empty<object>(), current = (object?)null,
                      parentEmail = " Parent.Of.Import@Nowhere.Test " },
                new { name = "Bad parent", email = otherEmail, history = Array.Empty<object>(), current = (object?)null,
                      parentEmail = athleteEmail }
            }
        };

        // An athlete's email cannot be a parent's: the whole import stops.
        Assert.Equal(3, await RunAsync(data, apply: true));
        Assert.False(await QueryAsync(db => db.Invitations.AnyAsync(x => x.Email == "parent.of.import@nowhere.test")));

        var good = new { athletes = new[] { ((object[])data.GetType().GetProperty("athletes")!.GetValue(data)!)[0] } };
        Assert.Equal(0, await RunAsync(good, apply: true));
        var invitation = await QueryAsync(db => db.Invitations.AsNoTracking().SingleAsync(x => x.Email == "parent.of.import@nowhere.test"));
        Assert.Equal(BeyondMovement.Modules.Identity.Domain.UserRole.Parent, invitation.Role);
        Assert.Equal(profile, invitation.AthleteProfileId);
        Assert.Equal(sentBefore, Emails());   // set up, never emailed: the coach sends it with Resend

        // Again: nothing new.
        Assert.Equal(0, await RunAsync(good, apply: true));
        Assert.Equal(1, await QueryAsync(db => db.Invitations.CountAsync(x => x.Email == "parent.of.import@nowhere.test")));
        Assert.Equal(sentBefore, Emails());

        // The coach's Resend (adding the same email on the athlete) emails a fresh code, still one invitation.
        var admin = await AdminAsync();
        var resend = await admin.PostAsJsonAsync($"/api/v1/athletes/{athlete}/parents", new { email = "parent.of.import@nowhere.test" });
        Assert.Equal(System.Net.HttpStatusCode.Created, resend.StatusCode);
        Assert.Equal(sentBefore + 1, Emails());
        Assert.Equal(1, await QueryAsync(db => db.Invitations.CountAsync(x => x.Email == "parent.of.import@nowhere.test")));
    }
}
