using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Points;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture: these tests count points, replies and notifications per athlete.</summary>
public sealed class PointsApiFactory : ApiFactory
{
    private int _counter;

    public async Task<(Guid UserId, string Email)> NewAthleteAsync()
    {
        var ordinal = Interlocked.Increment(ref _counter);
        var email = $"points{ordinal}@nowhere.test";

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = await AthleteApiFactory.AddAthleteAsync(
            db, scope.ServiceProvider, email, $"Points {ordinal}", "Tennis", new DateOnly(2008, 1, 1));
        return (userId, email);
    }
}

/// <summary>
/// Points: replies to "Beyond Movement Today" (20, once a day), attended sessions (50, with the
/// 12/20 milestones in blocks of 20), the monthly reply bonus, the coach's awards, the 9:00
/// notification and the shop the coach stocks.
/// </summary>
public sealed class PointsTests(PointsApiFactory factory) : IClassFixture<PointsApiFactory>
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

    private static async Task<int> BalanceAsync(HttpClient athlete) =>
        (await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/points")).GetProperty("balance").GetInt32();

    private static async Task<JsonElement[]> HistoryAsync(HttpClient athlete) =>
        [.. (await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/points/history")).GetProperty("items").EnumerateArray()];

    // ------------------------------------------------------------------ Beyond Movement Today

    [Fact]
    public async Task A_reply_earns_20_once_an_edit_earns_nothing_and_the_coach_reads_it_under_the_day()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var admin = await AdminAsync();

        var today = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/today");
        Assert.Equal(JsonValueKind.Null, today.GetProperty("reply").ValueKind);
        Assert.Equal(20, today.GetProperty("replyPoints").GetInt32());
        var text = today.GetProperty("text").GetString();
        Assert.Equal((await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/quote")).GetProperty("text").GetString(), text);

        var empty = await athlete.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        var first = await (await athlete.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "Stay calm under pressure." }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(20, first.GetProperty("pointsEarned").GetInt32());
        Assert.Equal(20, first.GetProperty("balance").GetInt32());

        var edit = await athlete.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "Stay calm, breathe, focus." });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var edited = await edit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, edited.GetProperty("pointsEarned").GetInt32());
        Assert.Equal(20, edited.GetProperty("balance").GetInt32());

        var again = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/today");
        Assert.Equal("Stay calm, breathe, focus.", again.GetProperty("reply").GetProperty("text").GetString());

        var history = await HistoryAsync(athlete);
        var line = Assert.Single(history);
        Assert.Equal("TodayReply", line.GetProperty("reason").GetString());
        Assert.Equal(20, line.GetProperty("points").GetInt32());

        var days = await admin.GetFromJsonAsync<JsonElement>("/api/v1/today-replies");
        var day = days.GetProperty("items").EnumerateArray().First();
        Assert.Equal(today.GetProperty("date").GetString(), day.GetProperty("date").GetString());
        Assert.Equal(text, day.GetProperty("text").GetString());
        var reply = day.GetProperty("replies").EnumerateArray().Single(x => x.GetProperty("athleteUserId").GetGuid() == athleteId);
        Assert.Equal("Stay calm, breathe, focus.", reply.GetProperty("text").GetString());
        Assert.Equal(1, reply.GetProperty("currentStreak").GetInt32());

        // Only the coach reads replies.
        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync("/api/v1/today-replies")).StatusCode);
    }

    [Fact]
    public void A_streak_counts_days_in_a_row_up_to_today_or_yesterday()
    {
        var today = new DateOnly(2026, 12, 18);
        Assert.Equal(3, PointsService.Streak(new HashSet<DateOnly> { today, today.AddDays(-1), today.AddDays(-2), today.AddDays(-4) }, today).CurrentStreak);
        Assert.Equal(2, PointsService.Streak(new HashSet<DateOnly> { today.AddDays(-1), today.AddDays(-2) }, today).CurrentStreak);
        Assert.Equal(0, PointsService.Streak(new HashSet<DateOnly> { today.AddDays(-2) }, today).CurrentStreak);
        Assert.Equal(2, PointsService.Streak(new HashSet<DateOnly> { today, new(2026, 12, 1), new(2026, 11, 30) }, today).RepliesThisMonth);
    }

    [Fact]
    public async Task Replying_on_20_days_of_a_month_earns_50_once_and_19_days_earn_nothing()
    {
        var (twenty, twentyClient) = await AthleteAsync();
        var (nineteen, nineteenClient) = await AthleteAsync();
        var coachId = await WithDbAsync(db => db.Users.Where(x => x.Id == twenty).Select(x => x.CoachId).SingleAsync());

        await WithDbAsync(async db =>
        {
            for (var day = 1; day <= 20; day++)
                db.TodayReplies.Add(TodayReply.Write(coachId, twenty, new DateOnly(2026, 11, day), "t", "r", DateTime.UtcNow));
            for (var day = 1; day <= 19; day++)
                db.TodayReplies.Add(TodayReply.Write(coachId, nineteen, new DateOnly(2026, 11, day), "t", "r", DateTime.UtcNow));
            db.TodayReplies.Add(TodayReply.Write(coachId, nineteen, new DateOnly(2026, 12, 1), "t", "r", DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });

        async Task PayNovemberAsync()
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MonthlyRepliesBonusJob>().PayAsync(new DateOnly(2026, 11, 1), CancellationToken.None);
        }

        await PayNovemberAsync();
        await PayNovemberAsync();

        Assert.Equal(50, await BalanceAsync(twentyClient));
        Assert.Equal("MonthlyReplies", Assert.Single(await HistoryAsync(twentyClient)).GetProperty("reason").GetString());
        Assert.Equal(0, await BalanceAsync(nineteenClient));
        Assert.True(await WithDbAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == twenty && x.Type == NotificationType.PointsEarned)));
    }

    [Fact]
    public async Task Every_morning_each_active_athlete_is_called_once()
    {
        var (athleteId, _) = await AthleteAsync();

        for (var i = 0; i < 2; i++)
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<DailyTodayNotificationJob>().RunAsync(CancellationToken.None);
        }

        var calls = await WithDbAsync(db => db.Notifications
            .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.BeyondMovementToday).ToListAsync());
        var call = Assert.Single(calls);
        Assert.Equal("Good Morning, this is your calling from Beyond Movement Today", call.Title);
        Assert.Equal("/athlete/today", call.Link);
    }

    // ------------------------------------------------------------------ sessions

    [Theory]
    [InlineData(1, 0)]
    [InlineData(11, 0)]
    [InlineData(12, 1250)]
    [InlineData(13, 0)]
    [InlineData(20, 2500)]
    [InlineData(24, 1250)]
    [InlineData(32, 0)]
    [InlineData(36, 1250)]
    [InlineData(40, 2500)]
    [InlineData(48, 1250)]
    [InlineData(60, 3750)]
    public void The_12_bonus_repeats_every_12_and_the_20_bonus_every_20(int session, int points) =>
        Assert.Equal(points, PointsRules.MilestonesFor(session).Sum(x => x.Points));

    [Fact]
    public async Task An_attended_session_earns_50_and_the_12th_adds_1250()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var admin = await AdminAsync();
        var (coachId, profileId) = await WithDbAsync(async db => (
            await db.Users.Where(x => x.Id == athleteId).Select(x => x.CoachId).SingleAsync(),
            await db.AthleteProfiles.Where(x => x.UserId == athleteId).Select(x => x.Id).SingleAsync()));

        // Eleven sessions already earned since points began.
        await WithDbAsync(async db =>
        {
            for (var i = 0; i < 11; i++)
                db.PointsEntries.Add(PointsEntry.Earn(coachId, athleteId, 50, PointsReason.SessionAttended, $"session:{Guid.NewGuid()}", DateTime.UtcNow.AddDays(-30)));
            return await db.SaveChangesAsync();
        });

        var option = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = $"Points package {athleteId:N}", sessions = 4, defaultPriceMinor = 400_000L,
            features = Features.Open("Weekly video call")
        });
        var optionId = (await option.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteId}/packages", new { packageOptionId = optionId })).EnsureSuccessStatusCode();

        var start = DateTime.UtcNow.AddMinutes(-5);
        var created = await admin.PostAsJsonAsync("/api/v1/sessions/manual", new
        {
            athleteProfileId = profileId, startUtc = start, endUtc = start.AddHours(1),
            deliveryType = "Online", locationOrPlatform = "Zoom"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync($"/api/v1/sessions/{sessionId}/attend", new { outcome = "Attended" })).StatusCode);

        Assert.Equal(11 * 50 + 50 + 1250, await BalanceAsync(athlete));
        var history = await HistoryAsync(athlete);
        var milestone = history.Single(x => x.GetProperty("reason").GetString() == "SessionMilestone");
        Assert.Equal(1250, milestone.GetProperty("points").GetInt32());
        Assert.Equal("Your 12th session", milestone.GetProperty("note").GetString());
        Assert.True(await WithDbAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == athleteId && x.Type == NotificationType.PointsEarned)));

        var view = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/athletes/{athleteId}/points");
        Assert.Equal(11 * 50 + 50 + 1250, view.GetProperty("balance").GetInt32());
    }

    // ------------------------------------------------------------------ coach awards

    [Fact]
    public async Task The_coach_gives_points_to_several_athletes_with_her_reason()
    {
        var (first, firstClient) = await AthleteAsync();
        var (second, secondClient) = await AthleteAsync();
        var admin = await AdminAsync();

        var unknown = await admin.PostAsJsonAsync("/api/v1/points/awards",
            new { athleteUserIds = new[] { first, Guid.NewGuid() }, points = 100, reason = "Great match" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(0, await BalanceAsync(firstClient));

        var noReason = await admin.PostAsJsonAsync("/api/v1/points/awards",
            new { athleteUserIds = new[] { first }, points = 100, reason = "" });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);

        var awarded = await admin.PostAsJsonAsync("/api/v1/points/awards",
            new { athleteUserIds = new[] { first, second }, points = 100, reason = "Great match" });
        Assert.Equal(HttpStatusCode.OK, awarded.StatusCode);
        Assert.Equal(2, (await awarded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("awarded").GetInt32());

        foreach (var client in new[] { firstClient, secondClient })
        {
            Assert.Equal(100, await BalanceAsync(client));
            var line = Assert.Single(await HistoryAsync(client));
            Assert.Equal("CoachAward", line.GetProperty("reason").GetString());
            Assert.Equal("Great match", line.GetProperty("note").GetString());
        }

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/points/athletes");
        Assert.Equal(100, list.EnumerateArray().Single(x => x.GetProperty("athleteUserId").GetGuid() == second).GetProperty("balance").GetInt32());

        Assert.Equal(HttpStatusCode.Forbidden,
            (await firstClient.PostAsJsonAsync("/api/v1/points/awards", new { athleteUserIds = new[] { first }, points = 5, reason = "me" })).StatusCode);
    }

    [Fact]
    public async Task Everyone_signed_in_reads_the_same_rules()
    {
        var (_, athlete) = await AthleteAsync();
        var rules = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/points/rules");
        var points = rules.GetProperty("rules").EnumerateArray().ToDictionary(x => x.GetProperty("key").GetString()!, x => x.GetProperty("points").GetInt32());
        Assert.Equal(20, points["TodayReply"]);
        Assert.Equal(50, points["SessionAttended"]);
        Assert.Equal(50, points["MonthlyReplies"]);
        Assert.Equal(1250, points["FirstMilestone"]);
        Assert.Equal(2500, points["SecondMilestone"]);
    }

    // ------------------------------------------------------------------ shop

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 2, 3];

    [Fact]
    public async Task The_coach_stocks_the_shop_with_a_verified_picture()
    {
        var admin = await AdminAsync();

        var upload = await (await admin.PostAsJsonAsync("/api/v1/shop-items/image-uploads",
            new { contentType = "image/jpeg", sizeBytes = Jpeg.Length })).Content.ReadFromJsonAsync<JsonElement>();
        var key = upload.GetProperty("imageKey").GetString()!;
        Assert.StartsWith("shop-items/", key);

        // Not uploaded yet.
        var early = await admin.PostAsJsonAsync("/api/v1/shop-items", new { name = "Water bottle", points = 500, imageKey = key });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early.StatusCode);

        factory.Storage.SimulatePut(upload.GetProperty("uploadUrl").GetString()!, Jpeg, "image/jpeg");
        var created = await admin.PostAsJsonAsync("/api/v1/shop-items", new { name = "Water bottle", description = "Beyond Movement bottle", points = 500, imageKey = key });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith(FakeObjectStorage.Host, item.GetProperty("imageUrl").GetString());
        var id = item.GetProperty("id").GetGuid();

        var forged = await admin.PostAsJsonAsync("/api/v1/shop-items", new { name = "Bad", points = 5, imageKey = "session-notes/x.jpg" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, forged.StatusCode);

        var edited = await admin.PutAsJsonAsync($"/api/v1/shop-items/{id}", new { name = "Water bottle", points = 400, imageKey = (string?)null });
        Assert.Equal(400, (await edited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("points").GetInt32());
        Assert.False(factory.Storage.Exists(key));

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/shop-items");
        Assert.Contains(list.EnumerateArray(), x => x.GetProperty("id").GetGuid() == id);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/shop-items/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/shop-items/{id}")).StatusCode);

        var (_, athlete) = await AthleteAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync("/api/v1/shop-items")).StatusCode);
    }

    [Fact]
    public async Task Sessions_attended_since_launch_are_paid_once_with_milestones_in_order_and_imported_ones_are_not()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var (coachId, profileId) = await WithDbAsync(async db => (
            await db.Users.Where(x => x.Id == athleteId).Select(x => x.CoachId).SingleAsync(),
            await db.AthleteProfiles.Where(x => x.UserId == athleteId).Select(x => x.Id).SingleAsync()));

        // Twelve sessions attended in the app, one imported from before the app, one follow-up call.
        await WithDbAsync(async db =>
        {
            var start = DateTime.UtcNow.AddDays(-20);
            for (var i = 0; i < 14; i++)
            {
                var at = start.AddDays(i);
                var session = i == 13
                    ? BeyondMovement.Modules.Scheduling.Domain.Session.CreateFollowUpCall(coachId, profileId, at, 30, at.AddDays(-1))
                    : BeyondMovement.Modules.Scheduling.Domain.Session.CreateManual(coachId, profileId, at, at.AddHours(1),
                        BeyondMovement.Modules.Scheduling.Domain.DeliveryType.Online, "Zoom", at.AddDays(-1));
                if (i == 12) session.MarkImported();
                session.Resolve(BeyondMovement.Modules.Scheduling.Domain.SessionStatus.Attended, 0, coachId, at.AddHours(1));
                db.Sessions.Add(session);
            }
            return await db.SaveChangesAsync();
        });

        async Task<int> BackfillAsync(bool apply)
        {
            using var scope = factory.Services.CreateScope();
            var rows = await scope.ServiceProvider.GetRequiredService<PointsService>().BackfillSessionsAsync(apply, CancellationToken.None);
            return rows.Single(x => x.AthleteUserId == athleteId).NewPoints;
        }

        Assert.Equal(12 * 50 + 1250, await BackfillAsync(apply: false));
        Assert.Equal(0, await BalanceAsync(athlete));
        Assert.Equal(12 * 50 + 1250, await BackfillAsync(apply: true));
        Assert.Equal(0, await BackfillAsync(apply: true));
        Assert.Equal(12 * 50 + 1250, await BalanceAsync(athlete));

        var history = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/points/history?pageSize=50");
        var lines = history.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(13, lines.Count);
        Assert.Equal("Your 12th session", lines.Single(x => x.GetProperty("reason").GetString() == "SessionMilestone").GetProperty("note").GetString());
    }
}
