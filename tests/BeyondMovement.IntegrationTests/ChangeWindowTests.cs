using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Athletes may cancel or reschedule a session only up to 24 hours before it starts; the coach
/// always may. Sessions are written directly, so no call reaches Calendly: observations have no
/// Calendly event to cancel, and rescheduling only hands back a link.
/// </summary>
public sealed class ChangeWindowTests(MessagingApiFactory factory) : IClassFixture<MessagingApiFactory>
{
    [Fact]
    public async Task An_athlete_cannot_cancel_inside_24_hours_but_the_coach_can()
    {
        var soon = await ObservationAsync(DateTime.UtcNow.AddHours(20));
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var admin = await factory.AdminAsync();

        var refused = await athlete.PostAsJsonAsync($"/api/v1/sessions/{soon}/cancel", new { reason = "Busy" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("CHANGE_WINDOW_CLOSED", await ErrorCodeAsync(refused));

        var byCoach = await admin.PostAsJsonAsync($"/api/v1/sessions/{soon}/cancel", new { reason = "Coach unwell" });
        Assert.Equal(HttpStatusCode.OK, byCoach.StatusCode);

        // Already cancelled: a repeated tap stays harmless, even inside the window.
        var again = await athlete.PostAsJsonAsync($"/api/v1/sessions/{soon}/cancel", new { reason = "Busy" });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task An_athlete_can_cancel_more_than_24_hours_ahead()
    {
        var later = await ObservationAsync(DateTime.UtcNow.AddDays(3));
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);

        var response = await athlete.PostAsJsonAsync($"/api/v1/sessions/{later}/cancel", new { reason = "Exams" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Cancelled", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Rescheduling_follows_the_same_window()
    {
        var soon = await CalendlySessionAsync(DateTime.UtcNow.AddHours(10));
        var later = await CalendlySessionAsync(DateTime.UtcNow.AddDays(2));
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);
        var admin = await factory.AdminAsync();

        Assert.Equal("CHANGE_WINDOW_CLOSED", await ErrorCodeAsync(await athlete.GetAsync($"/api/v1/sessions/{soon}/reschedule")));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/v1/sessions/{soon}/reschedule")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await athlete.GetAsync($"/api/v1/sessions/{later}/reschedule")).StatusCode);
    }

    [Fact]
    public async Task Every_session_says_when_the_athlete_can_no_longer_change_it()
    {
        var start = DateTime.UtcNow.AddDays(5);
        var id = await CalendlySessionAsync(start);
        var athlete = await factory.AthleteAsync(MessagingApiFactory.Casey);

        var session = await athlete.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{id}");

        var deadline = session.GetProperty("athleteChangeDeadlineUtc").GetDateTime().ToUniversalTime();
        var startUtc = session.GetProperty("startUtc").GetDateTime().ToUniversalTime();
        Assert.Equal(TimeSpan.FromHours(24), startUtc - deadline);
    }

    private async Task<Guid> ObservationAsync(DateTime startUtc)
    {
        var adminId = await factory.AdminIdAsync();
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Casey);
        using var db = factory.Db();
        var session = Session.CreateObservation(adminId, profileId, startUtc, startUtc.AddHours(2), "Club", true, DateTime.UtcNow);
        db.Context.Sessions.Add(session);
        await db.Context.SaveChangesAsync();
        return session.Id;
    }

    private async Task<Guid> CalendlySessionAsync(DateTime startUtc)
    {
        var adminId = await factory.AdminIdAsync();
        var profileId = await factory.ProfileIdAsync(MessagingApiFactory.Casey);
        var key = Guid.NewGuid().ToString("N");
        using var db = factory.Db();
        var session = Session.Create(adminId, profileId, new CalendlySessionData(
            $"https://calendly.test/events/{key}", $"https://calendly.test/invitees/{key}", "https://calendly.test/types/online",
            startUtc, startUtc.AddHours(1), DeliveryType.Online, "Zoom", null,
            "https://calendly.test/cancel", "https://calendly.test/reschedule"), DateTime.UtcNow);
        db.Context.Sessions.Add(session);
        await db.Context.SaveChangesAsync();
        return session.Id;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();
}
