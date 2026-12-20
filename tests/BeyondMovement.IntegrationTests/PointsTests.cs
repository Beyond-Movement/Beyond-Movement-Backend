using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Points;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture: these tests count points, replies and notifications per athlete.</summary>
public sealed class PointsApiFactory : ApiFactory
{
    private int _counter;

    public void SetPilot(string? emails) => Services.GetRequiredService<IConfiguration>()[PointsAccess.PilotEmailsKey] = emails ?? "";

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
/// Points: replies to "Beyond Movement Today" (20, once a day), attended sessions (50), every 3rd
/// finished package (1,500), the monthly reply bonus, the coach's awards, the 9:00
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

        var mine = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/points");
        Assert.Equal(1, mine.GetProperty("currentStreak").GetInt32());
        Assert.Equal(1, mine.GetProperty("repliesThisMonth").GetInt32());

        var again = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/today");
        Assert.Equal("Stay calm, breathe, focus.", again.GetProperty("reply").GetProperty("text").GetString());

        var history = await HistoryAsync(athlete);
        var line = Assert.Single(history);
        Assert.Equal("TodayReply", line.GetProperty("reason").GetString());
        Assert.Single(await WithDbAsync(db => db.Notifications
            .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.PointsEarned).ToListAsync()));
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
    public async Task The_coach_hears_about_a_first_reply_unless_she_switches_it_off()
    {
        var admin = await AdminAsync();
        var coachId = await WithDbAsync(db => db.Users.Where(x => x.Email == ApiFactory.AdminEmail).Select(x => x.Id).SingleAsync());

        Task<List<Notification>> CoachHeardAsync(Guid replyId) => WithDbAsync(db => db.Notifications
            .Where(x => x.RecipientUserId == coachId && x.Type == NotificationType.TodayReplyShared && x.SubjectId == replyId)
            .ToListAsync());

        static async Task<Guid> ReplyAsync(HttpClient athlete, string text) =>
            (await (await athlete.PutAsJsonAsync("/api/v1/me/today/reply", new { text }))
                .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reply").GetProperty("id").GetGuid();

        // On from the start.
        var defaults = await admin.GetFromJsonAsync<JsonElement>("/api/v1/notifications/preferences");
        Assert.True(defaults.GetProperty("todayRepliesEnabled").GetBoolean());

        var (athleteId, athlete) = await AthleteAsync();
        var replyId = await ReplyAsync(athlete, "Breathe first.");
        await ReplyAsync(athlete, "Breathe first, then act.");   // an edit: not news

        var heard = Assert.Single(await CoachHeardAsync(replyId));
        Assert.Equal("/admin/profile/today-responses", heard.Link);
        var name = await WithDbAsync(db => db.Users.Where(x => x.Id == athleteId).Select(x => x.FullName).SingleAsync());
        Assert.Contains(name!, heard.Body);
        Assert.False(heard.EmailWanted);

        try
        {
            var off = await admin.PutAsJsonAsync("/api/v1/notifications/preferences",
                new { pushEnabled = true, emailEnabled = true, sessionRemindersEnabled = true, todayRepliesEnabled = false });
            Assert.False((await off.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("todayRepliesEnabled").GetBoolean());

            // An older app saves the three switches it knows: the fourth stays as it was.
            var older = await admin.PutAsJsonAsync("/api/v1/notifications/preferences",
                new { pushEnabled = true, emailEnabled = true, sessionRemindersEnabled = true });
            Assert.False((await older.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("todayRepliesEnabled").GetBoolean());

            var (_, quiet) = await AthleteAsync();
            Assert.Empty(await CoachHeardAsync(await ReplyAsync(quiet, "Unheard.")));
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/notifications/preferences",
                new { pushEnabled = true, emailEnabled = true, sessionRemindersEnabled = true, todayRepliesEnabled = true });
        }
    }

    [Fact]
    public async Task The_rules_carry_the_coachs_names()
    {
        var (_, client) = await AthleteAsync();
        var rules = await client.GetFromJsonAsync<JsonElement>("/api/v1/points/rules");
        var titles = rules.GetProperty("rules").EnumerateArray()
            .ToDictionary(x => x.GetProperty("key").GetString()!, x => x);

        Assert.Equal("Beyond Movement Today", titles["TodayReply"].GetProperty("title").GetString());
        Assert.Equal("From Mind To Body - Weekly Dose", titles["SessionAttended"].GetProperty("title").GetString());
        Assert.Equal("Beyond Movement Today Guru", titles["MonthlyReplies"].GetProperty("title").GetString());
        Assert.Equal("Record 20 Beyond Movement Today responses a month.", titles["MonthlyReplies"].GetProperty("description").GetString());
        Assert.Equal("From Mind To Body - Consistently!", titles["PackagesBonus"].GetProperty("title").GetString());
        Assert.Contains("finish, not buy", titles["PackagesBonus"].GetProperty("description").GetString());
        Assert.Equal("Above & Beyond", titles["CoachAward"].GetProperty("title").GetString());
        Assert.DoesNotContain(rules.GetProperty("rules").EnumerateArray(), x => x.GetProperty("description").GetString()!.Contains("points"));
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
        var entry = Assert.Single(await HistoryAsync(twentyClient));
        Assert.Equal("MonthlyReplies", entry.GetProperty("reason").GetString());
        Assert.Equal("Beyond Movement Today Guru", entry.GetProperty("title").GetString());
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
        Assert.Equal("Come share your response and earn your tokens.", call.Body);
        Assert.Equal("/athlete/today", call.Link);
    }

    // ------------------------------------------------------------------ sessions and packages

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(3, 1500)]
    [InlineData(4, 0)]
    [InlineData(6, 1500)]
    [InlineData(9, 1500)]
    public void Every_3rd_paid_package_earns_1500(int packages, int points) =>
        Assert.Equal(points, PointsRules.PackagesBonusFor(packages));

    private async Task<Guid> OptionAsync(HttpClient admin, long priceMinor)
    {
        var option = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = $"Points package {Guid.NewGuid():N}", sessions = 4, defaultPriceMinor = priceMinor,
            features = Features.Open("Weekly video call")
        });
        option.EnsureSuccessStatusCode();
        return (await option.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task CloseActivePackageAsync(HttpClient admin, Guid athleteUserId)
    {
        var packageId = await WithDbAsync(async db =>
        {
            var profileId = await db.AthleteProfiles.Where(x => x.UserId == athleteUserId).Select(x => x.Id).SingleAsync();
            return await db.PurchasedPackages.Where(x => x.AthleteProfileId == profileId
                && x.Status == BeyondMovement.Modules.Packages.Domain.PurchasedPackageStatus.Active).Select(x => x.Id).SingleAsync();
        });
        (await admin.PostAsync($"/api/v1/packages/{packageId}/close", null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_attended_session_earns_50()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var admin = await AdminAsync();
        var profileId = await WithDbAsync(db => db.AthleteProfiles.Where(x => x.UserId == athleteId).Select(x => x.Id).SingleAsync());

        // A sponsored package: free, so it earns no package points.
        (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteId}/packages", new { packageOptionId = await OptionAsync(admin, 0) }))
            .EnsureSuccessStatusCode();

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

        Assert.Equal(50, await BalanceAsync(athlete));
        Assert.Equal("SessionAttended", Assert.Single(await HistoryAsync(athlete)).GetProperty("reason").GetString());
        var told = Assert.Single(await WithDbAsync(db => db.Notifications
            .Where(x => x.RecipientUserId == athleteId && x.Type == NotificationType.PointsEarned).ToListAsync()));
        Assert.Equal("You earned 50 tokens", told.Title);
    }

    [Fact]
    public async Task The_3rd_finished_package_earns_1500_and_packages_that_ended_before_do_not_count()
    {
        var (athleteId, athlete) = await AthleteAsync();
        var admin = await AdminAsync();
        var profileId = await WithDbAsync(db => db.AthleteProfiles.Where(x => x.UserId == athleteId).Select(x => x.Id).SingleAsync());
        var paidOption = await OptionAsync(admin, 400_000);
        var freeOption = await OptionAsync(admin, 0);

        async Task SellAsync(Guid option) =>
            (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteId}/packages", new { packageOptionId = option })).EnsureSuccessStatusCode();

        // One that ended before points counted packages: it has no end date.
        await SellAsync(paidOption);
        await CloseActivePackageAsync(admin, athleteId);
        await WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"""update "PurchasedPackages" set "EndedAtUtc" = null where "AthleteProfileId" = {profileId}"""));

        // Two paid ones end (closed), and a free one in between doesn't count.
        for (var i = 0; i < 2; i++)
        {
            await SellAsync(paidOption);
            await CloseActivePackageAsync(admin, athleteId);
        }
        await SellAsync(freeOption);
        await CloseActivePackageAsync(admin, athleteId);
        Assert.Equal(0, await BalanceAsync(athlete));

        // The third paid one ends by being used up: its last session.
        var oneSession = await admin.PostAsJsonAsync("/api/v1/package-options", new
        {
            name = $"Points single {Guid.NewGuid():N}", sessions = 1, defaultPriceMinor = 100_000L,
            features = Features.Open("Weekly video call")
        });
        oneSession.EnsureSuccessStatusCode();
        await SellAsync((await oneSession.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());

        var start = DateTime.UtcNow.AddMinutes(-5);
        var created = await admin.PostAsJsonAsync("/api/v1/sessions/manual", new
        {
            athleteProfileId = profileId, startUtc = start, endUtc = start.AddHours(1),
            deliveryType = "Online", locationOrPlatform = "Zoom"
        });
        var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/sessions/{sessionId}/attend", new { outcome = "Attended" })).EnsureSuccessStatusCode();

        Assert.Equal(50 + 1500, await BalanceAsync(athlete));
        var bonus = (await HistoryAsync(athlete)).Single(x => x.GetProperty("reason").GetString() == "PackagesBonus");
        Assert.Equal("Your 3rd package", bonus.GetProperty("note").GetString());
        Assert.True(await WithDbAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == athleteId
            && x.Type == NotificationType.PointsEarned && x.Title == "You earned 1,500 tokens")));

        // Closing a used-up package again changes nothing.
        var usedUp = await WithDbAsync(db => db.PurchasedPackages.Where(x => x.AthleteProfileId == profileId)
            .OrderByDescending(x => x.CreatedAtUtc).Select(x => x.Id).FirstAsync());
        await admin.PostAsync($"/api/v1/packages/{usedUp}/close", null);
        Assert.Equal(50 + 1500, await BalanceAsync(athlete));
    }

    [Fact]
    public async Task A_test_account_is_left_out_of_finance_and_the_dashboard()
    {
        var (athleteId, email) = await factory.NewAthleteAsync();
        var admin = await AdminAsync();
        await AttendOneSessionAsync(admin, athleteId);

        async Task<(long Income, int Sessions, bool Listed, bool OnProfile)> ReadAsync()
        {
            var summary = await admin.GetFromJsonAsync<JsonElement>("/api/v1/finance/summary?period=AllTime");
            var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/v1/dashboard/admin?period=AllTime");
            var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/purchases?pageSize=100");
            var mine = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/purchases?athleteId={athleteId}");
            return (summary.GetProperty("incomeMinor").GetInt64(),
                dashboard.GetProperty("statistics").GetProperty("attendedSessions").GetInt32(),
                list.GetProperty("items").EnumerateArray().Any(x => x.GetProperty("athleteUserId").GetGuid() == athleteId),
                mine.GetProperty("items").GetArrayLength() > 0);
        }

        var before = await ReadAsync();
        Assert.True(before.Listed);

        var config = factory.Services.GetRequiredService<IConfiguration>();
        config[BeyondMovement.Api.Reports.ReportExclusions.EmailsKey] = email.ToUpperInvariant();
        try
        {
            var after = await ReadAsync();
            Assert.Equal(before.Income - 400_000, after.Income);
            Assert.Equal(before.Sessions - 1, after.Sessions);
            Assert.False(after.Listed);
            Assert.True(after.OnProfile);
        }
        finally
        {
            config[BeyondMovement.Api.Reports.ReportExclusions.EmailsKey] = "";
        }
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
        Assert.Equal(1500, points["PackagesBonus"]);
        Assert.False(points.ContainsKey("FirstMilestone"));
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

    // ------------------------------------------------------------------ trial for a few athletes first

    private async Task AttendOneSessionAsync(HttpClient admin, Guid athleteId)
    {
        var profileId = await WithDbAsync(db => db.AthleteProfiles.Where(x => x.UserId == athleteId).Select(x => x.Id).SingleAsync());
        (await admin.PostAsJsonAsync($"/api/v1/athletes/{athleteId}/packages", new { packageOptionId = await OptionAsync(admin, 400_000) }))
            .EnsureSuccessStatusCode();
        var start = DateTime.UtcNow.AddMinutes(-5);
        var created = await admin.PostAsJsonAsync("/api/v1/sessions/manual", new
        {
            athleteProfileId = profileId, startUtc = start, endUtc = start.AddHours(1),
            deliveryType = "Online", locationOrPlatform = "Zoom"
        });
        var sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/sessions/{sessionId}/attend", new { outcome = "Attended" })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task While_points_are_tried_only_the_trial_athletes_see_earn_and_are_called()
    {
        var (trialId, trialEmail) = await factory.NewAthleteAsync();
        var (otherId, otherEmail) = await factory.NewAthleteAsync();
        var trial = await SignInAsync(trialEmail, AthleteApiFactory.AthletePassword);
        var other = await SignInAsync(otherEmail, AthleteApiFactory.AthletePassword);
        var admin = await AdminAsync();

        factory.SetPilot($" {trialEmail.ToUpperInvariant()} , someone@nowhere.test");
        try
        {
            Assert.True((await trial.GetFromJsonAsync<JsonElement>("/api/v1/me/points")).GetProperty("enabled").GetBoolean());
            Assert.False((await other.GetFromJsonAsync<JsonElement>("/api/v1/me/points")).GetProperty("enabled").GetBoolean());

            // Replying.
            Assert.Equal(HttpStatusCode.OK, (await trial.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "Ready." })).StatusCode);
            var refused = await other.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "Ready." });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("POINTS_NOT_AVAILABLE", await refused.Content.ReadAsStringAsync());

            // Sessions.
            await AttendOneSessionAsync(admin, trialId);
            await AttendOneSessionAsync(admin, otherId);
            Assert.Equal(20 + 50, await BalanceAsync(trial));
            Assert.Equal(0, await BalanceAsync(other));

            // The 9:00 call.
            using (var scope = factory.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<DailyTodayNotificationJob>().RunAsync(CancellationToken.None);
            Assert.True(await WithDbAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == trialId && x.Type == NotificationType.BeyondMovementToday)));
            Assert.False(await WithDbAsync(db => db.Notifications.AnyAsync(x => x.RecipientUserId == otherId && x.Type == NotificationType.BeyondMovementToday)));

            // Nanno sees and gives points to the trial athletes only.
            var list = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/points/athletes")).EnumerateArray()
                .Select(x => x.GetProperty("athleteUserId").GetGuid()).ToList();
            Assert.Contains(trialId, list);
            Assert.DoesNotContain(otherId, list);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/v1/points/awards",
                new { athleteUserIds = new[] { otherId }, points = 10, reason = "Early" })).StatusCode);
            Assert.False((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/athletes/{otherId}/points")).GetProperty("enabled").GetBoolean());
            Assert.True((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/athletes/{trialId}/points")).GetProperty("enabled").GetBoolean());
        }
        finally
        {
            factory.SetPilot(null);
        }

        // Launch: everyone.
        Assert.True((await other.GetFromJsonAsync<JsonElement>("/api/v1/me/points")).GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await other.PutAsJsonAsync("/api/v1/me/today/reply", new { text = "Ready." })).StatusCode);
    }
}
