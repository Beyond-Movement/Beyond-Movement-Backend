using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Calendly;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeyondMovement.IntegrationTests;

/// <summary>A Calendly that books, cancels and reports slots in memory, and can be told to refuse.</summary>
public sealed class FakeReschedulingCalendly : ICalendlyClient
{
    public const string TypeUri = "https://api.calendly.com/event_types/coaching";

    public ConcurrentQueue<CreateCalendlyInvitee> Created { get; } = new();

    /// <summary>The Calendly event each booking created, by its start time.</summary>
    public ConcurrentDictionary<DateTime, string> CreatedEvents { get; } = new();
    public ConcurrentQueue<string> Cancelled { get; } = new();
    public HashSet<DateTime> Free { get; } = [];
    public HashSet<string> RefuseToCancel { get; } = [];

    /// <summary>The link's location options. Empty, as most tests need, means "no location".</summary>
    public List<CalendlyLocationOption> Locations { get; } = [];

    public Task<CalendlyEventType> GetEventTypeAsync(string eventTypeUri, CancellationToken ct) =>
        Task.FromResult(new CalendlyEventType(TypeUri, "Coaching", 60, true, "https://calendly.com/coach/coaching", [.. Locations]));

    /// <summary>How often availability was asked for: a booking should not need to.</summary>
    public int AvailabilityCalls;

    public Task<IReadOnlyList<CalendlySlot>> GetAvailableTimesAsync(string eventTypeUri, DateTime fromUtc, DateTime toUtc,
        CancellationToken ct)
    {
        Interlocked.Increment(ref AvailabilityCalls);
        return Task.FromResult<IReadOnlyList<CalendlySlot>>(
            [.. Free.Where(x => x >= fromUtc && x < toUtc).Select(x => new CalendlySlot(x, "https://calendly.com/x"))]);
    }

    public Task<CalendlyInvitee> CreateInviteeAsync(CreateCalendlyInvitee request, CancellationToken ct)
    {
        // As Calendly does: a time that is not an open slot is refused when booked.
        if (!Free.Contains(request.StartUtc))
            throw new CalendlyApiException(CalendlyFailureKind.Validation, "Calendly rejected the request.");
        Created.Enqueue(request);
        var id = Guid.NewGuid().ToString("N");
        CreatedEvents[request.StartUtc] = $"https://api.calendly.com/scheduled_events/{id}";
        return Task.FromResult(new CalendlyInvitee(
            $"https://api.calendly.com/scheduled_events/{id}/invitees/{id}", $"https://api.calendly.com/scheduled_events/{id}",
            TypeUri, request.Email, request.Name, request.StartUtc, request.StartUtc.AddHours(1), "active",
            request.Location ?? "Zoom", null, "https://calendly.test/cancel", "https://calendly.test/reschedule", false, null, null,
            // As Calendly reports it on the scheduled event: "zoom", not the request's "zoom_conference".
            request.LocationKind == "zoom_conference" ? "zoom" : request.LocationKind));
    }

    /// <summary>Join links Calendly has by now, by event: a Zoom meeting is created after the booking.</summary>
    public ConcurrentDictionary<string, string> MeetingUrls { get; } = new();

    public Task<string?> GetMeetingUrlAsync(string eventUri, CancellationToken ct) =>
        Task.FromResult(MeetingUrls.TryGetValue(eventUri, out var url) ? url : null);

    public Task CancelEventAsync(string eventUri, string? reason, CancellationToken ct)
    {
        if (RefuseToCancel.Contains(eventUri))
            throw new CalendlyApiException(CalendlyFailureKind.Unavailable, "Calendly refused.");
        Cancelled.Enqueue(eventUri);
        return Task.CompletedTask;
    }

    public Task<CalendlyAccount> GetCurrentUserAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<CalendlyEventType>> GetEventTypesAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<CalendlyInvitee>> GetScheduledInviteesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        throw new NotSupportedException();
}

public sealed class ReschedulingApiFactory : ApiFactory
{
    public const string Athlete = "riley@reschedule.test";
    public const string OtherAthlete = "sky@reschedule.test";

    public FakeReschedulingCalendly Calendly { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Calendly:ApiToken"] = "test-token",
            ["Calendly:EventTypes:0:Uri"] = FakeReschedulingCalendly.TypeUri,
            ["Calendly:EventTypes:0:DeliveryType"] = "Online"
        }));
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<ICalendlyClient>();
            s.AddSingleton<ICalendlyClient>(Calendly);
        });
    }

    protected override async Task InitializeCoreAsync()
    {
        await base.InitializeCoreAsync();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Athlete, "Riley Reschedule", "Tennis", new DateOnly(2001, 1, 1));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, OtherAthlete, "Sky Reschedule", "Golf", new DateOnly(2002, 2, 2));
    }
}

/// <summary>
/// Moving a session in the app (book the new time, then cancel the old, or neither), who made each
/// change, the late and outside-the-app flags, and the counters the coach sees.
/// </summary>
public sealed class ReschedulingTests(ReschedulingApiFactory factory) : IClassFixture<ReschedulingApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record AuthPayload(string AccessToken);

    // ================================================================ in the app

    [Fact]
    public async Task An_athlete_moves_a_session_in_the_app_and_the_coach_is_told()
    {
        var (sessionId, eventUri) = await SessionAsync(ReschedulingApiFactory.Athlete, DateTime.UtcNow.AddDays(3));
        var newStart = FreeSlot(DateTime.UtcNow.AddDays(4));
        var athlete = await SignInAsync(ReschedulingApiFactory.Athlete);

        var response = await RescheduleAsync(athlete, sessionId, newStart, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var moved = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var movedId = moved.GetProperty("id").GetGuid();
        Assert.NotEqual(sessionId, movedId);
        Assert.Equal(newStart, moved.GetProperty("startUtc").GetDateTime().ToUniversalTime());
        Assert.Equal("coaching", moved.GetProperty("eventTypeId").GetString());

        // Calendly: the new time booked for the athlete, and only then the old one cancelled.
        Assert.Contains(factory.Calendly.Created, x => x.StartUtc == newStart && x.Email == ReschedulingApiFactory.Athlete);
        Assert.Contains(eventUri, factory.Calendly.Cancelled);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var old = await db.Sessions.AsNoTracking().SingleAsync(x => x.Id == sessionId);
            Assert.Equal(SessionStatus.Cancelled, old.Status);
            Assert.Equal("Rescheduled", old.CancellationReason);

            var changes = await db.SchedulingChanges.AsNoTracking().Where(x => x.SessionId == movedId || x.SessionId == sessionId).ToListAsync();
            var rescheduled = Assert.Single(changes, x => x.Type == SchedulingChangeType.Rescheduled);
            Assert.Equal(SchedulingActor.Athlete, rescheduled.ChangedBy);
            Assert.True(rescheduled.ViaApp);
            Assert.False(rescheduled.Late);
            Assert.DoesNotContain(changes, x => x.Type == SchedulingChangeType.Cancelled);
            // The booking half is recorded but never announced as a "new booking".
            Assert.NotNull(Assert.Single(changes, x => x.Type == SchedulingChangeType.Booked).PublishedAtUtc);

            await scope.ServiceProvider.GetRequiredService<SchedulingChangeNotificationJob>().RunAsync(CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var athleteId = await UserIdAsync(db, ReschedulingApiFactory.Athlete);
            var notes = await db.Notifications.AsNoTracking().Where(x => x.SubjectId == movedId).ToListAsync();
            var forCoach = Assert.Single(notes);
            Assert.NotEqual(athleteId, forCoach.RecipientUserId);
            Assert.Equal(NotificationType.SessionRescheduled, forCoach.Type);
            Assert.Equal("Session rescheduled", forCoach.Title);
        }

        var counters = await CountersAsync(ReschedulingApiFactory.Athlete);
        Assert.True(counters.GetProperty("reschedules").GetProperty("total").GetInt32() >= 1);
    }

    [Fact]
    public async Task Retrying_a_reschedule_with_the_same_key_moves_it_once()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.OtherAthlete, DateTime.UtcNow.AddDays(3));
        var newStart = FreeSlot(DateTime.UtcNow.AddDays(5));
        var athlete = await SignInAsync(ReschedulingApiFactory.OtherAthlete);
        var key = Guid.NewGuid().ToString();

        var first = await (await RescheduleAsync(athlete, sessionId, newStart, key)).Content.ReadFromJsonAsync<JsonElement>(Json);
        var again = await RescheduleAsync(athlete, sessionId, newStart, key);

        Assert.True(again.IsSuccessStatusCode);
        Assert.Equal(first.GetProperty("id").GetGuid(), (await again.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid());
        Assert.Single(factory.Calendly.Created, x => x.StartUtc == newStart);
    }

    [Fact]
    public async Task Inside_24_hours_the_athlete_is_refused_and_the_coach_is_not_counted()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.OtherAthlete, DateTime.UtcNow.AddHours(12));
        var newStart = FreeSlot(DateTime.UtcNow.AddDays(6));
        var athlete = await SignInAsync(ReschedulingApiFactory.OtherAthlete);
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var before = await CountersAsync(ReschedulingApiFactory.OtherAthlete);

        var refused = await RescheduleAsync(athlete, sessionId, newStart, Guid.NewGuid().ToString());
        Assert.Equal("CHANGE_WINDOW_CLOSED", await ErrorCodeAsync(refused));
        Assert.DoesNotContain(factory.Calendly.Created, x => x.StartUtc == newStart);

        var byCoach = await RescheduleAsync(admin, sessionId, newStart, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, byCoach.StatusCode);

        var after = await CountersAsync(ReschedulingApiFactory.OtherAthlete);
        Assert.Equal(before.GetProperty("reschedules").GetProperty("total").GetInt32(),
            after.GetProperty("reschedules").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task If_the_old_time_cannot_be_cancelled_the_new_booking_is_undone()
    {
        var (sessionId, eventUri) = await SessionAsync(ReschedulingApiFactory.Athlete, DateTime.UtcNow.AddDays(3));
        var newStart = FreeSlot(DateTime.UtcNow.AddDays(7));
        factory.Calendly.RefuseToCancel.Add(eventUri);
        var athlete = await SignInAsync(ReschedulingApiFactory.Athlete);

        var response = await RescheduleAsync(athlete, sessionId, newStart, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        // The new booking was made, then cancelled again, because the old one could not be.
        Assert.Single(factory.Calendly.Created, x => x.StartUtc == newStart);
        Assert.Contains(factory.Calendly.CreatedEvents[newStart], factory.Calendly.Cancelled);
        Assert.DoesNotContain(eventUri, factory.Calendly.Cancelled);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(SessionStatus.Scheduled, (await db.Sessions.AsNoTracking().SingleAsync(x => x.Id == sessionId)).Status);
        Assert.False(await db.Sessions.AnyAsync(x => x.ScheduledStartUtc == newStart));
    }

    [Fact]
    public async Task A_time_that_is_no_longer_free_and_an_observation_are_refused()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.Athlete, DateTime.UtcNow.AddDays(3));
        var athlete = await SignInAsync(ReschedulingApiFactory.Athlete);

        var taken = await RescheduleAsync(athlete, sessionId, DateTime.UtcNow.AddDays(8).Date.AddHours(9), Guid.NewGuid().ToString());
        Assert.Equal("SLOT_UNAVAILABLE", await ErrorCodeAsync(taken));

        Guid observation;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profileId = await ProfileIdAsync(db, ReschedulingApiFactory.Athlete);
            var adminId = await UserIdAsync(db, ApiFactory.AdminEmail);
            var start = DateTime.UtcNow.AddDays(5);
            var s = Session.CreateObservation(adminId, profileId, start, start.AddHours(1), "Club", false, DateTime.UtcNow);
            db.Sessions.Add(s);
            await db.SaveChangesAsync();
            observation = s.Id;
        }

        var response = await RescheduleAsync(athlete, observation, FreeSlot(DateTime.UtcNow.AddDays(9)), Guid.NewGuid().ToString());
        Assert.Equal("SESSION_NOT_RESCHEDULABLE", await ErrorCodeAsync(response));
    }

    // ============================================================ through Calendly

    [Fact]
    public async Task A_late_cancellation_through_Calendly_is_flagged_counted_and_worded_for_the_coach()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.OtherAthlete, DateTime.UtcNow.AddHours(5));
        var before = await CountersAsync(ReschedulingApiFactory.OtherAthlete);

        await ProcessWebhookAsync(sessionId, cancelerType: "invitee");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var change = await db.SchedulingChanges.AsNoTracking()
                .SingleAsync(x => x.SessionId == sessionId && x.Type == SchedulingChangeType.Cancelled);
            Assert.Equal(SchedulingActor.Athlete, change.ChangedBy);
            Assert.True(change.Late);
            Assert.False(change.ViaApp);

            await scope.ServiceProvider.GetRequiredService<SchedulingChangeNotificationJob>().RunAsync(CancellationToken.None);
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var adminId = await UserIdAsync(db, ApiFactory.AdminEmail);
            var forCoach = await db.Notifications.AsNoTracking().SingleAsync(x => x.SubjectId == sessionId && x.RecipientUserId == adminId);
            Assert.Equal("Late cancellation", forCoach.Title);
            Assert.EndsWith("through Calendly, not the app.", forCoach.Body);
        }

        var after = await CountersAsync(ReschedulingApiFactory.OtherAthlete);
        foreach (var field in new[] { "total", "late", "outsideApp" })
            Assert.Equal(before.GetProperty("cancellations").GetProperty(field).GetInt32() + 1,
                after.GetProperty("cancellations").GetProperty(field).GetInt32());
    }

    [Fact]
    public async Task The_coach_cancelling_in_Calendly_is_not_counted_against_the_athlete()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.Athlete, DateTime.UtcNow.AddDays(2));
        var before = await CountersAsync(ReschedulingApiFactory.Athlete);

        await ProcessWebhookAsync(sessionId, cancelerType: "host");

        var after = await CountersAsync(ReschedulingApiFactory.Athlete);
        Assert.Equal(before.GetProperty("cancellations").GetProperty("total").GetInt32(),
            after.GetProperty("cancellations").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Calendlys_own_reschedule_is_not_also_a_cancellation()
    {
        var (sessionId, _) = await SessionAsync(ReschedulingApiFactory.Athlete, DateTime.UtcNow.AddDays(2));

        await ProcessWebhookAsync(sessionId, cancelerType: "invitee", rescheduled: true);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.SchedulingChanges.AnyAsync(x => x.SessionId == sessionId && x.Type == SchedulingChangeType.Cancelled));
    }

    // ================================================================= helpers

    private async Task<(Guid SessionId, string EventUri)> SessionAsync(string athleteEmail, DateTime startUtc)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profileId = await ProfileIdAsync(db, athleteEmail);
        var adminId = await UserIdAsync(db, ApiFactory.AdminEmail);
        var key = Guid.NewGuid().ToString("N");
        var eventUri = $"https://api.calendly.com/scheduled_events/{key}";
        var session = Session.Create(adminId, profileId, new CalendlySessionData(
            eventUri, $"{eventUri}/invitees/{key}", FakeReschedulingCalendly.TypeUri,
            startUtc, startUtc.AddHours(1), DeliveryType.Online, "Zoom", null,
            "https://calendly.test/cancel", "https://calendly.test/reschedule"), DateTime.UtcNow.AddDays(-7));
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return (session.Id, eventUri);
    }

    private DateTime FreeSlot(DateTime around)
    {
        var slot = new DateTime(around.Year, around.Month, around.Day, around.Hour, 0, 0, DateTimeKind.Utc);
        factory.Calendly.Free.Add(slot);
        return slot;
    }

    /// <summary>A Calendly invitee.canceled webhook for this session, processed as the job would.</summary>
    private async Task ProcessWebhookAsync(Guid sessionId, string cancelerType, bool rescheduled = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.Sessions.AsNoTracking().SingleAsync(x => x.Id == sessionId);
        var email = await (from p in db.AthleteProfiles join u in db.Users on p.UserId equals u.Id
                           where p.Id == session.AthleteProfileId select u.Email).SingleAsync();

        var json = JsonSerializer.Serialize(new
        {
            created_at = DateTime.UtcNow,
            @event = "invitee.canceled",
            payload = new
            {
                uri = session.CalendlyInviteeUri,
                @event = session.CalendlyEventUri,
                event_type = FakeReschedulingCalendly.TypeUri,
                email,
                name = "Athlete",
                status = "canceled",
                rescheduled,
                cancellation = new { reason = "Something came up", canceler_type = cancelerType },
                scheduled_event = new { start_time = session.ScheduledStartUtc, end_time = session.ScheduledEndUtc }
            }
        });

        var raw = CalendlyWebhookEvent.Receive(Guid.NewGuid().ToString("N"), "invitee.canceled", json, DateTime.UtcNow);
        db.CalendlyWebhookEvents.Add(raw);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<CalendlySynchronizationJobs>().ProcessWebhookAsync(raw.Id, CancellationToken.None);
    }

    private async Task<JsonElement> CountersAsync(string athleteEmail)
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        using var scope = factory.Services.CreateScope();
        var id = await UserIdAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), athleteEmail);
        return await admin.GetFromJsonAsync<JsonElement>($"/api/v1/athletes/{id}/session-changes", Json);
    }

    private static Task<HttpResponseMessage> RescheduleAsync(HttpClient client, Guid sessionId, DateTime startUtc, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sessions/{sessionId}/reschedule")
        {
            Content = JsonContent.Create(new { startUtc, timeZone = "Africa/Cairo" })
        };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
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

    private static Task<Guid> UserIdAsync(AppDbContext db, string email) =>
        db.Users.Where(x => x.Email == email).Select(x => x.Id).SingleAsync();

    private static Task<Guid> ProfileIdAsync(AppDbContext db, string email) =>
        (from u in db.Users join p in db.AthleteProfiles on u.Id equals p.UserId where u.Email == email select p.Id).SingleAsync();

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();
}
