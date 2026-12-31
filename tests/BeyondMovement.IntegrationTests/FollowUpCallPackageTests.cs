using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: the dashboard totals below count every attended session in it.</summary>
public sealed class FollowUpCallApiFactory : ApiFactory;

/// <summary>
/// A parent's follow-up call is free. It never takes a session from the athlete's package, never
/// claims a place in it ("Session 1 out of 4"), and is not counted as a coaching session on the
/// dashboard, whichever way the coach marks it.
/// </summary>
public sealed class FollowUpCallPackageTests(FollowUpCallApiFactory factory) : IClassFixture<FollowUpCallApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record AuthPayload(string AccessToken);

    [Fact]
    public async Task A_follow_up_call_claims_no_place_in_the_package_before_or_after_it_is_marked()
    {
        var admin = await AdminAsync();
        var (userId, profileId) = await NewAthleteAsync("Farah Followup");
        var packageId = await PurchaseAsync(admin, userId, "Follow-up place package", sessions: 4);
        var callId = await FollowUpCallAsync(profileId);

        var before = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/sessions/{callId}/package-progress", Json);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("sessionNumber").ValueKind);
        Assert.Equal(0, before.GetProperty("usedSessions").GetInt32());

        var attend = await admin.PostAsJsonAsync($"/api/v1/sessions/{callId}/attend", new { outcome = "Attended" });
        Assert.Equal(HttpStatusCode.OK, attend.StatusCode);
        var body = await attend.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, body.GetProperty("consumedSessionCount").GetInt32());
        Assert.Equal(4, await RemainingAsync(packageId));
    }

    [Fact]
    public async Task A_missed_follow_up_call_takes_nothing_even_when_the_coach_says_to_deduct()
    {
        var admin = await AdminAsync();
        var (userId, profileId) = await NewAthleteAsync("Nour Noshow");
        var packageId = await PurchaseAsync(admin, userId, "Follow-up no-show package", sessions: 4);
        var callId = await FollowUpCallAsync(profileId);

        var response = await admin.PostAsJsonAsync($"/api/v1/sessions/{callId}/attend",
            new { outcome = "NoShow", deductSession = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, body.GetProperty("consumedSessionCount").GetInt32());
        Assert.Equal("NoShow", body.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal(4, await RemainingAsync(packageId));
        using var scope = factory.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Sessions.AsNoTracking()
            .SingleAsync(x => x.Id == callId);
        Assert.Null(session.PackageId);
        Assert.False(session.DeductionPending);
    }

    [Fact]
    public async Task The_dashboard_does_not_count_a_follow_up_call_as_a_coaching_session()
    {
        var admin = await AdminAsync();
        var (_, profileId) = await NewAthleteAsync("Dina Dashboard");
        var callId = await FollowUpCallAsync(profileId);
        var before = await StatisticsAsync(admin);

        (await admin.PostAsJsonAsync($"/api/v1/sessions/{callId}/attend", new { outcome = "Attended" }))
            .EnsureSuccessStatusCode();
        var after = await StatisticsAsync(admin);

        Assert.Equal(before.GetProperty("attendedSessions").GetInt32(), after.GetProperty("attendedSessions").GetInt32());
        Assert.Equal(before.GetProperty("totalMinutes").GetInt32(), after.GetProperty("totalMinutes").GetInt32());
        Assert.Equal(after.GetProperty("attendedSessions").GetInt32(),
            after.GetProperty("onlineSessions").GetInt32() + after.GetProperty("faceToFaceSessions").GetInt32()
            + after.GetProperty("observationSessions").GetInt32());
    }

    private static async Task<JsonElement> StatisticsAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/admin?period=AllTime", Json)).GetProperty("statistics");

    /// <summary>An accepted follow-up call that has already happened, as accepting one creates it.</summary>
    private async Task<Guid> FollowUpCallAsync(Guid profileId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var coachId = await db.AthleteProfiles.Where(x => x.Id == profileId).Select(x => x.CoachId).SingleAsync();
        var session = Session.CreateFollowUpCall(coachId, profileId, DateTime.UtcNow.AddHours(-2),
            FollowUpRequest.DurationMinutes, DateTime.UtcNow.AddDays(-1));
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    private async Task<int> RemainingAsync(Guid packageId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PurchasedPackages.AsNoTracking()
            .Where(x => x.Id == packageId).Select(x => x.RemainingSessions).SingleAsync();
    }

    private async Task<(Guid UserId, Guid ProfileId)> NewAthleteAsync(string name)
    {
        var email = $"{Guid.NewGuid():N}@followup.test";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, email, name, "Tennis", new DateOnly(2010, 1, 1));
        var profileId = await db.AthleteProfiles.Where(x => x.UserId == userId).Select(x => x.Id).SingleAsync();
        return (userId, profileId);
    }

    private static async Task<Guid> PurchaseAsync(HttpClient admin, Guid athleteUserId, string optionName, int sessions)
    {
        var option = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = optionName,
            sessions,
            defaultPriceMinor = 400_000L,
            features = Features.Open("Weekly video call")
        });
        if (option.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"option {(int)option.StatusCode}: {await option.Content.ReadAsStringAsync()}");
        var optionId = (await option.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var purchase = await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteUserId}/packages", new { packageOptionId = optionId });
        if (purchase.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"purchase {(int)purchase.StatusCode}: {await purchase.Content.ReadAsStringAsync()}");
        return (await purchase.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<HttpClient> AdminAsync()
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }
}
