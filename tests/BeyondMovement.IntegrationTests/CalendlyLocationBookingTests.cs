using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Bug sheet #26 and #29: a Calendly link that offers New Cairo in person and a video call. Booking
/// the video call failed (it was asked for a location only an address has), and the session's
/// type came from the link rather than from where it actually is. Its own fixture, because it
/// changes the fake Calendly's locations.
/// </summary>
public sealed class CalendlyLocationBookingTests : IClassFixture<ReschedulingApiFactory>
{
    private const string NewCairo = "Beyond Movement, New Cairo";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record AuthPayload(string AccessToken);
    private readonly ReschedulingApiFactory factory;

    public CalendlyLocationBookingTests(ReschedulingApiFactory factory)
    {
        this.factory = factory;
        if (factory.Calendly.Locations.Count == 0)
        {
            factory.Calendly.Locations.Add(new CalendlyLocationOption("physical", NewCairo));
            factory.Calendly.Locations.Add(new CalendlyLocationOption("zoom_conference", null));
        }
    }

    [Fact]
    public async Task Choosing_the_video_call_books_without_a_typed_location_and_is_online()
    {
        var (admin, profileId) = await CoachAndAthleteAsync("video@locations.test");
        var start = FreeSlot(DateTime.UtcNow.AddDays(5));

        var availabilityBefore = factory.Calendly.AvailabilityCalls;
        var response = await BookForAsync(admin, profileId, start, "zoom_conference", null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        // One Calendly booking call, no "is it still free?" round trip before it.
        Assert.Equal(availabilityBefore, factory.Calendly.AvailabilityCalls);
        var sent = factory.Calendly.Created.Single(x => x.StartUtc == start);
        Assert.Equal("zoom_conference", sent.LocationKind);
        Assert.Null(sent.Location);
        Assert.Equal(DeliveryType.Online, await DeliveryOfAsync(response));
    }

    [Fact]
    public async Task Choosing_New_Cairo_sends_its_address_and_is_face_to_face()
    {
        var (admin, profileId) = await CoachAndAthleteAsync("newcairo@locations.test");
        var start = FreeSlot(DateTime.UtcNow.AddDays(6));

        // The app may send the kind alone; the link's own address is filled in for Calendly.
        var response = await BookForAsync(admin, profileId, start, "physical", null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(NewCairo, factory.Calendly.Created.Single(x => x.StartUtc == start).Location);
        // The link is configured Online; where the session is says otherwise.
        Assert.Equal(DeliveryType.FaceToFace, await DeliveryOfAsync(response));
    }

    [Fact]
    public async Task A_zoom_link_created_after_the_booking_is_fetched_and_kept()
    {
        var (admin, profileId) = await CoachAndAthleteAsync("zoomlink@locations.test");
        var start = FreeSlot(DateTime.UtcNow.AddDays(7));
        var booked = await BookForAsync(admin, profileId, start, "zoom_conference", null);
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        var id = (await booked.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();

        // Saved before Calendly had made the Zoom meeting: no link yet.
        var before = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{id}/meeting-link", Json);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("url").ValueKind);

        // Calendly now has it: asked once, then kept on the session.
        factory.Calendly.MeetingUrls[factory.Calendly.CreatedEvents[start]] = "https://zoom.us/j/123";
        var after = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{id}/meeting-link", Json);
        Assert.Equal("https://zoom.us/j/123", after.GetProperty("url").GetString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("https://zoom.us/j/123", (await db.Sessions.SingleAsync(x => x.Id == id)).MeetingUrl);
    }

    private async Task<DeliveryType> DeliveryOfAsync(HttpResponseMessage response)
    {
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.Sessions.SingleAsync(x => x.Id == id)).DeliveryType;
    }

    private async Task<(HttpClient Admin, Guid ProfileId)> CoachAndAthleteAsync(string email)
    {
        Guid profileId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, email, "Lou Location", "Tennis",
                new DateOnly(2002, 2, 2));
            profileId = await (from u in db.Users join p in db.AthleteProfiles on u.Id equals p.UserId
                               where u.Email == email select p.Id).SingleAsync();
        }
        var admin = factory.CreateClient();
        var login = await admin.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (admin, profileId);
    }

    private static Task<HttpResponseMessage> BookForAsync(HttpClient client, Guid profileId, DateTime startUtc,
        string locationKind, string? location)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/scheduling/athletes/{profileId}/bookings")
        {
            Content = JsonContent.Create(new
            {
                eventTypeId = "coaching", startUtc, timeZone = "Africa/Cairo", locationKind, location
            })
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(request);
    }

    private DateTime FreeSlot(DateTime around)
    {
        var slot = new DateTime(around.Year, around.Month, around.Day, around.Hour, 0, 0, DateTimeKind.Utc);
        factory.Calendly.Free.Add(slot);
        return slot;
    }
}
