using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture: these tests count announcements and broadcast notifications.</summary>
public sealed class AthleteHomeApiFactory : PurchaseApiFactory;

/// <summary>
/// What reaches every athlete's Home: the coach's announcements, the weekly nudge to book, and
/// sessions that stay listed until they end.
/// </summary>
public sealed class AthleteHomeTests(AthleteHomeApiFactory factory) : IClassFixture<AthleteHomeApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record AuthPayload(string AccessToken, string RefreshToken);

    private async Task<HttpClient> SignInAsync(string email, string password)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private Task<HttpClient> AdminAsync() => SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

    private async Task<(Guid UserId, HttpClient Client)> AthleteAsync()
    {
        var (userId, email) = await factory.NewAthleteAsync();
        return (userId, await SignInAsync(email, AthleteApiFactory.AthletePassword));
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>A session for the athlete, written straight to the database at any time, past included.</summary>
    private Task<Guid> SessionAsync(Guid athleteUserId, DateTime startUtc, DateTime endUtc) => WithDbAsync(async db =>
    {
        var profile = await db.AthleteProfiles.SingleAsync(x => x.UserId == athleteUserId);
        var session = Session.CreateManual(profile.CoachId, profile.Id, startUtc, endUtc,
            DeliveryType.Online, null, DateTime.UtcNow);
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    });

    [Fact]
    public async Task The_coach_announces_and_every_athlete_sees_it_until_it_expires()
    {
        var admin = await AdminAsync();
        var (athleteId, athlete) = await AthleteAsync();

        Assert.Empty((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/announcements")).EnumerateArray());

        var before = DateTime.UtcNow;
        var created = await admin.PostAsJsonAsync("/api/v1/announcements", new { text = "  No sessions Friday.  " });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var announcement = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = announcement.GetProperty("id").GetGuid();
        Assert.Equal("No sessions Friday.", announcement.GetProperty("text").GetString());
        Assert.True(announcement.GetProperty("isLive").GetBoolean());

        // 24 hours unless the coach says otherwise.
        var expires = announcement.GetProperty("expiresAtUtc").GetDateTime().ToUniversalTime();
        Assert.InRange(expires, before.AddHours(24).AddMinutes(-1), DateTime.UtcNow.AddHours(24).AddMinutes(1));

        var live = Assert.Single((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/announcements")).EnumerateArray());
        Assert.Equal("No sessions Friday.", live.GetProperty("text").GetString());

        // And the athlete was told.
        var notified = await WithDbAsync(db => db.Notifications
            .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.Announcement && x.SubjectId == id)
            .CountAsync());
        Assert.Equal(1, notified);

        // A different length, then taken down early.
        var inTwoHours = DateTime.UtcNow.AddHours(2);
        var edit = await admin.PutAsJsonAsync($"/api/v1/announcements/{id}",
            new { text = "No sessions Friday or Saturday.", expiresAtUtc = inTwoHours });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Equal("No sessions Friday or Saturday.",
            Assert.Single((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/announcements")).EnumerateArray())
                .GetProperty("text").GetString());

        var ended = await admin.PostAsync($"/api/v1/announcements/{id}/end", null);
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        Assert.Empty((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/announcements")).EnumerateArray());

        var history = await admin.GetFromJsonAsync<JsonElement>("/api/v1/announcements");
        var past = Assert.Single(history.EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);
        Assert.False(past.GetProperty("isLive").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/announcements/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/announcements/{id}")).StatusCode);
    }

    [Fact]
    public async Task An_announcement_must_end_in_the_future_and_within_30_days()
    {
        var admin = await AdminAsync();

        foreach (var expiresAtUtc in new[] { DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddDays(31) })
        {
            var response = await admin.PostAsJsonAsync("/api/v1/announcements", new { text = "Hi", expiresAtUtc });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync("/api/v1/announcements", new { text = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync("/api/v1/announcements", new { text = new string('a', 501) })).StatusCode);

        var (_, athlete) = await AthleteAsync();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await athlete.PostAsJsonAsync("/api/v1/announcements", new { text = "Me too" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/me/announcements")).StatusCode);
    }

    [Fact]
    public async Task On_saturday_athletes_with_nothing_booked_for_the_coming_week_are_reminded_once()
    {
        var (idle, _) = await AthleteAsync();
        var (booked, _) = await AthleteAsync();
        var (quiet, _) = await AthleteAsync();
        await SessionAsync(booked, DateTime.UtcNow.AddDays(3), DateTime.UtcNow.AddDays(3).AddHours(1));
        await WithDbAsync(async db =>
        {
            var preferences = NotificationPreference.Defaults(quiet, DateTime.UtcNow);
            preferences.Update(push: true, email: true, sessionReminders: false, todayReplies: null, DateTime.UtcNow);
            db.NotificationPreferences.Add(preferences);
            return await db.SaveChangesAsync();
        });

        for (var run = 0; run < 2; run++)
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<WeeklyBookingReminderJob>().RunAsync(CancellationToken.None);
        }

        var reminders = await WithDbAsync(db => db.Notifications
            .Where(x => x.Type == NotificationType.WeeklyBookingReminder)
            .Select(x => new { x.RecipientUserId, x.Body, x.Link })
            .ToListAsync());

        var mine = Assert.Single(reminders, x => x.RecipientUserId == idle);
        Assert.Equal(
            "New week, new targets, same solid mentality. Don't forget to book your weekly mental session.",
            mine.Body);
        Assert.Equal("/athlete/book", mine.Link);
        Assert.DoesNotContain(reminders, x => x.RecipientUserId == booked);
        Assert.DoesNotContain(reminders, x => x.RecipientUserId == quiet);

        // The coach is never nudged to book.
        var admins = await WithDbAsync(db => db.Users.Where(x => x.Role == UserRole.Admin).Select(x => x.Id).ToListAsync());
        Assert.DoesNotContain(reminders, x => admins.Contains(x.RecipientUserId));
    }

    [Fact]
    public async Task A_session_stays_on_home_until_it_ends()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var now = DateTime.UtcNow;
        var running = await SessionAsync(athleteId, now.AddMinutes(-30), now.AddMinutes(30));
        var over = await SessionAsync(athleteId, now.AddHours(-2), now.AddHours(-1));
        var later = await SessionAsync(athleteId, now.AddDays(1), now.AddDays(1).AddHours(1));

        var page = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/sessions/upcoming?limit=10");
        var ids = page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray();

        Assert.Equal([running, later], ids);
        Assert.DoesNotContain(over, ids);
    }
}
