using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Bug sheet #17: without a confirmed package an athlete may hold one booking, then waits for the
/// payment. Its own fixture, so its bookings never reach another test's fake Calendly.
/// </summary>
public sealed class BookingWithoutPackageTests(ReschedulingApiFactory factory) : IClassFixture<ReschedulingApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record AuthPayload(string AccessToken);

    [Fact]
    public async Task Without_a_package_an_athlete_books_once_and_more_after_payment()
    {
        const string email = "nopackage@reschedule.test";
        Guid athleteUserId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            athleteUserId = await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, email, "Nova Nopackage",
                "Tennis", new DateOnly(2003, 3, 3));
        }
        var athlete = await SignInAsync(email);

        // The first booking goes through, so a new athlete can start while payment is confirmed.
        var firstKey = Guid.NewGuid().ToString();
        var first = await BookAsync(athlete, FreeSlot(DateTime.UtcNow.AddDays(5)), firstKey);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstId = (await first.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();

        // A second waits for the package.
        var second = await BookAsync(athlete, FreeSlot(DateTime.UtcNow.AddDays(6)), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("PACKAGE_REQUIRED_TO_BOOK_MORE", await ErrorCodeAsync(second));

        // Retrying the first booking is not a second one.
        var retry = await BookAsync(athlete, FreeSlot(DateTime.UtcNow.AddDays(5)), firstKey);
        Assert.True(retry.IsSuccessStatusCode, await retry.Content.ReadAsStringAsync());
        Assert.Equal(firstId, (await retry.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid());

        // Once the coach confirms a package, booking is open again.
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var option = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = "Booking rule pack", sessions = 4, defaultPriceMinor = 400_000L,
            features = Features.Open("Weekly video call")
        });
        option.EnsureSuccessStatusCode();
        var optionId = (await option.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteUserId}/packages", new { packageOptionId = optionId }))
            .EnsureSuccessStatusCode();

        var third = await BookAsync(athlete, FreeSlot(DateTime.UtcNow.AddDays(6)), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, third.StatusCode);
    }

    [Fact]
    public async Task The_coach_books_calendly_slots_for_an_athlete_and_the_athlete_is_told()
    {
        const string email = "coachbooked@reschedule.test";
        Guid profileId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, email, "Cora Coachbooked",
                "Tennis", new DateOnly(2004, 4, 4));
            profileId = await (from u in db.Users join p in db.AthleteProfiles on u.Id equals p.UserId
                               where u.Email == email select p.Id).SingleAsync();
        }
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        // A real Calendly booking, in the athlete's name, so the slot is taken there too.
        var start = FreeSlot(DateTime.UtcNow.AddDays(8));
        var first = await BookForAsync(admin, profileId, start, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Contains(factory.Calendly.Created, x => x.StartUtc == start && x.Email == email);
        var sessionId = (await first.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();

        // The athlete's one-booking rule does not bind the coach.
        var second = await BookForAsync(admin, profileId, FreeSlot(DateTime.UtcNow.AddDays(9)), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var change = await db.SchedulingChanges.SingleAsync(x => x.SessionId == sessionId);
            Assert.Equal(SchedulingActor.Coach, change.ChangedBy);
        }

        // Athletes cannot book for someone else.
        var athlete = await SignInAsync(email);
        var refused = await BookForAsync(athlete, profileId, FreeSlot(DateTime.UtcNow.AddDays(10)), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    private static Task<HttpResponseMessage> BookForAsync(HttpClient client, Guid profileId, DateTime startUtc, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/scheduling/athletes/{profileId}/bookings")
        {
            Content = JsonContent.Create(new { eventTypeId = "coaching", startUtc, timeZone = "Africa/Cairo" })
        };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> BookAsync(HttpClient client, DateTime startUtc, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/scheduling/bookings")
        {
            Content = JsonContent.Create(new { eventTypeId = "coaching", startUtc, timeZone = "Africa/Cairo" })
        };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private DateTime FreeSlot(DateTime around)
    {
        var slot = new DateTime(around.Year, around.Month, around.Day, around.Hour, 0, 0, DateTimeKind.Utc);
        factory.Calendly.Free.Add(slot);
        return slot;
    }

    private async Task<HttpClient> SignInAsync(string email, string password = AthleteApiFactory.AthletePassword)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();
}
