using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Calendly;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeyondMovement.IntegrationTests;

public sealed class CalendlySyncApiFactory : ApiFactory;

/// <summary>
/// The Admin's "Sync Calendly": the comparison runs while the request waits and the response says
/// what happened, so the schedule read straight afterwards already shows it.
/// </summary>
public sealed class CalendlySyncNowTests(CalendlySyncApiFactory factory) : IClassFixture<CalendlySyncApiFactory>
{
    private const string OnlineEventType = "https://api.calendly.com/event_types/online-test";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record AuthPayload(string AccessToken);

    [Fact]
    public async Task Sync_creates_sessions_for_athletes_and_counts_bookings_it_cannot_match()
    {
        const string athleteEmail = "sync.athlete@beyondmovement.test";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, athleteEmail, "Sync Athlete", "Rowing", dateOfBirth: null);
        }
        var start = DateTime.UtcNow.Date.AddDays(3).AddHours(10);
        var calendly = new FakeCalendly(
            Invitee("athlete-booking", athleteEmail, start),
            Invitee("stranger-booking", "someone.else@example.test", start.AddHours(2)));
        using var app = Configured(calendly);
        var admin = await AdminClientAsync(app);

        var response = await admin.PostAsync("/api/v1/scheduling/refresh", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = await response.Content.ReadFromJsonAsync<CalendlySyncSummary>(Json);
        Assert.Equal(new CalendlySyncSummary(InviteesSeen: 2, Created: 1, Updated: 0, Cancelled: 0, Unmatched: 1), summary);

        using var check = app.Services.CreateScope();
        var after = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await after.Sessions.AnyAsync(x => x.CalendlyInviteeUri == calendly.Invitees[0].Uri));
        Assert.True(await after.CalendlyUnmatchedBookings.AnyAsync(x => x.CalendlyInviteeUri == calendly.Invitees[1].Uri));

        // A second press changes nothing: the session already exists.
        var again = await (await admin.PostAsync("/api/v1/scheduling/refresh", null))
            .Content.ReadFromJsonAsync<CalendlySyncSummary>(Json);
        Assert.Equal(0, again!.Created);
    }

    [Fact]
    public async Task Sync_says_Calendly_is_unavailable_when_Calendly_fails()
    {
        using var app = Configured(new FakeCalendly { Fails = true });
        var admin = await AdminClientAsync(app);

        var response = await admin.PostAsync("/api/v1/scheduling/refresh", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("CALENDLY_UNAVAILABLE", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sync_without_a_Calendly_token_is_unavailable()
    {
        var admin = await AdminClientAsync(factory);

        var response = await admin.PostAsync("/api/v1/scheduling/refresh", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private WebApplicationFactory<Program> Configured(FakeCalendly calendly) =>
        factory.WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Calendly:ApiToken"] = "test-token",
                ["Calendly:EventTypes:0:Uri"] = OnlineEventType,
                ["Calendly:EventTypes:0:DeliveryType"] = "Online",
            }));
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<ICalendlyClient>();
                s.AddSingleton<ICalendlyClient>(calendly);
            });
        });

    private static async Task<HttpClient> AdminClientAsync(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static CalendlyInvitee Invitee(string id, string email, DateTime startUtc) => new(
        Uri: $"https://api.calendly.com/scheduled_events/{id}/invitees/{id}",
        EventUri: $"https://api.calendly.com/scheduled_events/{id}",
        EventTypeUri: OnlineEventType, Email: email, Name: email, StartUtc: startUtc,
        EndUtc: startUtc.AddHours(1), Status: "active", Location: null, MeetingUrl: null,
        CancelUrl: null, RescheduleUrl: null, Rescheduled: false, OldInviteeUri: null, NewInviteeUri: null);

    private sealed class FakeCalendly(params CalendlyInvitee[] invitees) : ICalendlyClient
    {
        public CalendlyInvitee[] Invitees { get; } = invitees;
        public bool Fails { get; init; }

        public Task<IReadOnlyList<CalendlyInvitee>> GetScheduledInviteesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
            Fails ? throw new HttpRequestException("Calendly is down")
                  : Task.FromResult<IReadOnlyList<CalendlyInvitee>>(Invitees);

        public Task<CalendlyAccount> GetCurrentUserAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CalendlyEventType>> GetEventTypesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<CalendlyEventType> GetEventTypeAsync(string eventTypeUri, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CalendlySlot>> GetAvailableTimesAsync(string eventTypeUri, DateTime fromUtc, DateTime toUtc, CancellationToken ct) => throw new NotSupportedException();
        public Task<CalendlyInvitee> CreateInviteeAsync(CreateCalendlyInvitee request, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelEventAsync(string eventUri, string? reason, CancellationToken ct) => throw new NotSupportedException();
    }
}
