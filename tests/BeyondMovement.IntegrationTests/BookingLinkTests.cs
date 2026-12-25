using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeyondMovement.IntegrationTests;

/// <summary>A Calendly account with several links, and whatever bookings a test puts in it.</summary>
public sealed class FakeLinksCalendly : ICalendlyClient
{
    public const string Base = "https://api.calendly.com/event_types/";

    public ConcurrentDictionary<string, CalendlyEventType> Types { get; } = new();
    public ConcurrentQueue<CalendlyInvitee> Invitees { get; } = new();
    public int Forgotten;

    public void Add(string id, string name, params CalendlyLocationOption[] locations) =>
        Types[Base + id] = new CalendlyEventType(Base + id, name, 60, true, $"https://calendly.com/coach/{id}", locations);

    public void ForgetEventTypes() => Interlocked.Increment(ref Forgotten);

    public Task<IReadOnlyList<CalendlyEventType>> GetEventTypesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CalendlyEventType>>([.. Types.Values]);

    public Task<CalendlyEventType> GetEventTypeAsync(string eventTypeUri, CancellationToken ct) =>
        Task.FromResult(Types[eventTypeUri]);

    public Task<IReadOnlyList<CalendlySlot>> GetAvailableTimesAsync(string eventTypeUri, DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CalendlySlot>>([new CalendlySlot(fromUtc.AddHours(2), "https://calendly.com/x")]);

    public Task<IReadOnlyList<CalendlyInvitee>> GetScheduledInviteesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<CalendlyInvitee>>([.. Invitees]);

    public Task<CalendlyAccount> GetCurrentUserAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<CalendlyInvitee> CreateInviteeAsync(CreateCalendlyInvitee request, CancellationToken ct) => throw new NotSupportedException();
    public Task CancelEventAsync(string eventUri, string? reason, CancellationToken ct) => throw new NotSupportedException();
}

public sealed class BookingLinkApiFactory : ApiFactory
{
    public const string Athlete = "links.athlete@beyondmovement.test";
    public static readonly CalendlyLocationOption Address = new(CalendlyLocations.Physical, "Club, Masr El Gedida");

    public FakeLinksCalendly Calendly { get; } = new();

    public BookingLinkApiFactory()
    {
        // The two links the server is configured with, as in production, and links the coach
        // has made in Calendly since. Each test that changes a link uses its own.
        Calendly.Add("zayed-online", "Sheikh Zayed & Online", new(CalendlyLocations.Physical, "Zayed"), new("zoom_conference", null));
        Calendly.Add("cairo", "Masr El Gedida / New Cairo", Address);
        Calendly.Add("to-hide", "A link the coach will hide");
        Calendly.Add("new-listed", "Masr El Gedida Booking Link", Address);
        Calendly.Add("new-shown", "Another new link", Address);
        Calendly.Add("new-checks", "A link for the error checks");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Calendly:ApiToken"] = "test-token",
            ["Calendly:EventTypes:0:Uri"] = FakeLinksCalendly.Base + "zayed-online",
            ["Calendly:EventTypes:0:DeliveryType"] = "Online",
            ["Calendly:EventTypes:1:Uri"] = FakeLinksCalendly.Base + "cairo",
            ["Calendly:EventTypes:1:DeliveryType"] = "FaceToFace",
            ["Calendly:EventTypes:2:Uri"] = FakeLinksCalendly.Base + "to-hide",
            ["Calendly:EventTypes:2:DeliveryType"] = "Online",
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
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Athlete, "Links Athlete", "Squash", new DateOnly(2004, 4, 4));
    }
}

/// <summary>
/// The coach's Booking links screen: every Calendly link she has, a new one switched on from the
/// app rather than by editing the server's settings, and a hidden one that stops new bookings
/// without losing the sessions already booked through it.
/// </summary>
public sealed class BookingLinkTests(BookingLinkApiFactory factory) : IClassFixture<BookingLinkApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private sealed record AuthPayload(string AccessToken);
    private sealed record Link(string Id, string Name, string SchedulingUrl, DeliveryType DeliveryType, bool ShowInApp, bool IsNew);
    private sealed record SessionType(string Id, string Name, DeliveryType DeliveryType);

    [Fact]
    public async Task The_coach_sees_every_link_and_a_new_one_stays_off_the_Book_screen_until_she_turns_it_on()
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var forgottenBefore = factory.Calendly.Forgotten;

        var links = await admin.GetFromJsonAsync<Link[]>("/api/v1/scheduling/links", Json);

        var fresh = Assert.Single(links!, x => x.Id == "new-listed");
        Assert.True(fresh.IsNew);
        Assert.False(fresh.ShowInApp);
        Assert.Equal(DeliveryType.FaceToFace, fresh.DeliveryType); // it has an address
        Assert.Equal("https://calendly.com/coach/new-listed", fresh.SchedulingUrl);
        var zayed = Assert.Single(links!, x => x.Id == "zayed-online");
        Assert.Equal((DeliveryType.Online, true, false), (zayed.DeliveryType, zayed.ShowInApp, zayed.IsNew));
        var cairo = Assert.Single(links!, x => x.Id == "cairo");
        Assert.Equal((DeliveryType.FaceToFace, true, false), (cairo.DeliveryType, cairo.ShowInApp, cairo.IsNew));
        Assert.True(factory.Calendly.Forgotten > forgottenBefore, "the list must be read fresh from Calendly");

        var types = await SessionTypesAsync();
        Assert.Contains(types, x => x.Id == "zayed-online");
        Assert.Contains(types, x => x.Id == "cairo");
        Assert.DoesNotContain(types, x => x.Id == "new-listed");
    }

    [Fact]
    public async Task A_new_link_turned_on_is_bookable_in_the_app_and_its_bookings_sync()
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var start = DateTime.UtcNow.Date.AddDays(5).AddHours(12);
        var invitee = Invitee("new-shown", "booked-on-new-link", start);
        factory.Calendly.Invitees.Enqueue(invitee);

        var response = await admin.PutAsJsonAsync("/api/v1/scheduling/links/new-shown",
            new { showInApp = true, deliveryType = "FaceToFace" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await response.Content.ReadFromJsonAsync<Link>(Json);
        Assert.Equal((true, false, DeliveryType.FaceToFace), (saved!.ShowInApp, saved.IsNew, saved.DeliveryType));

        var type = Assert.Single(await SessionTypesAsync(), x => x.Id == "new-shown");
        Assert.Equal(DeliveryType.FaceToFace, type.DeliveryType);
        var athlete = await SignInAsync(BookingLinkApiFactory.Athlete);
        var from = DateTime.UtcNow.AddDays(1).ToString("O");
        var to = DateTime.UtcNow.AddDays(3).ToString("O");
        var slots = await athlete.GetAsync($"/api/v1/scheduling/session-types/new-shown/availability?fromUtc={from}&toUtc={to}");
        Assert.Equal(HttpStatusCode.OK, slots.StatusCode);

        // A booking someone made through the link before it was switched on now becomes a session.
        var sync = await admin.PostAsync("/api/v1/scheduling/refresh", null);
        Assert.Equal(HttpStatusCode.OK, sync.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.Sessions.SingleAsync(x => x.CalendlyInviteeUri == invitee.Uri);
        Assert.Equal(DeliveryType.FaceToFace, session.DeliveryType);

        // And the coach's list remembers her choice.
        var links = await admin.GetFromJsonAsync<Link[]>("/api/v1/scheduling/links", Json);
        Assert.True(Assert.Single(links!, x => x.Id == "new-shown").ShowInApp);
    }

    [Fact]
    public async Task A_hidden_link_takes_no_new_bookings_but_what_was_booked_through_it_still_syncs()
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        var response = await admin.PutAsJsonAsync("/api/v1/scheduling/links/to-hide",
            new { showInApp = false, deliveryType = "Online" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(await SessionTypesAsync(), x => x.Id == "to-hide");
        var athlete = await SignInAsync(BookingLinkApiFactory.Athlete);
        var from = DateTime.UtcNow.AddDays(1).ToString("O");
        var to = DateTime.UtcNow.AddDays(3).ToString("O");
        var slots = await athlete.GetAsync($"/api/v1/scheduling/session-types/to-hide/availability?fromUtc={from}&toUtc={to}");
        Assert.Equal(HttpStatusCode.NotFound, slots.StatusCode);

        var invitee = Invitee("to-hide", "booked-before-hiding", DateTime.UtcNow.Date.AddDays(6).AddHours(9), location: "zoom");
        factory.Calendly.Invitees.Enqueue(invitee);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/v1/scheduling/refresh", null)).StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Sessions.AnyAsync(x => x.CalendlyInviteeUri == invitee.Uri));
    }

    [Fact]
    public async Task Only_the_coach_can_change_a_link_and_only_to_online_or_face_to_face()
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var athlete = await SignInAsync(BookingLinkApiFactory.Athlete);

        var observation = await admin.PutAsJsonAsync("/api/v1/scheduling/links/new-checks",
            new { showInApp = true, deliveryType = "Observation" });
        var missing = await admin.PutAsJsonAsync("/api/v1/scheduling/links/new-checks", new { deliveryType = "Online" });
        var unknown = await admin.PutAsJsonAsync("/api/v1/scheduling/links/no-such-link",
            new { showInApp = true, deliveryType = "Online" });

        Assert.Equal(HttpStatusCode.BadRequest, observation.StatusCode);
        Assert.Contains("DELIVERY_TYPE_INVALID", await observation.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("EVENT_TYPE_INVALID", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync("/api/v1/scheduling/links")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.PutAsJsonAsync("/api/v1/scheduling/links/new-checks",
            new { showInApp = true, deliveryType = "Online" })).StatusCode);
        Assert.DoesNotContain(await SessionTypesAsync(), x => x.Id == "new-checks");
    }

    [Fact]
    public async Task Sync_asks_Calendly_afresh_for_the_links_too()
    {
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var before = factory.Calendly.Forgotten;

        await admin.PostAsync("/api/v1/scheduling/refresh", null);

        Assert.True(factory.Calendly.Forgotten > before);
    }

    private async Task<SessionType[]> SessionTypesAsync()
    {
        var athlete = await SignInAsync(BookingLinkApiFactory.Athlete);
        return (await athlete.GetFromJsonAsync<SessionType[]>("/api/v1/scheduling/session-types", Json))!;
    }

    private static CalendlyInvitee Invitee(string link, string id, DateTime startUtc, string location = "physical") => new(
        Uri: $"https://api.calendly.com/scheduled_events/{id}/invitees/{id}",
        EventUri: $"https://api.calendly.com/scheduled_events/{id}",
        EventTypeUri: FakeLinksCalendly.Base + link, Email: BookingLinkApiFactory.Athlete, Name: "Links Athlete",
        StartUtc: startUtc, EndUtc: startUtc.AddHours(1), Status: "active", Location: "Club", MeetingUrl: null,
        CancelUrl: null, RescheduleUrl: null, Rescheduled: false, OldInviteeUri: null, NewInviteeUri: null,
        LocationType: location);

    private async Task<HttpClient> SignInAsync(string email, string password = AthleteApiFactory.AthletePassword)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }
}
