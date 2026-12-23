using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Letters;
using BeyondMovement.Api.Operations;
using BeyondMovement.Infrastructure;
using BeyondMovement.SharedKernel;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture, with a clock the tests move through the year.</summary>
public sealed class LetterApiFactory : ApiFactory
{
    private int _counter;

    public FixedClock Clock { get; } = new();

    public void Set(string key, string? value) => Services.GetRequiredService<IConfiguration>()[key] = value ?? "";

    public async Task<(Guid UserId, string Email)> NewAthleteAsync()
    {
        var ordinal = Interlocked.Increment(ref _counter);
        var email = $"letter{ordinal}@nowhere.test";

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = await AthleteApiFactory.AddAthleteAsync(
            db, scope.ServiceProvider, email, $"Letter {ordinal}", "Tennis", new DateOnly(2010, 1, 1));
        return (userId, email);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(Clock);
            // Tokens are stamped from the pinned clock; see DashboardApiFactory.
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
                options => options.TokenValidationParameters.ValidateLifetime = false);
        });
    }
}

/// <summary>
/// "Letter to my 2027 self": written and saved as a draft, sealed so the athlete cannot read it,
/// counted down month by month in Cairo time, opened on 31 December. The coach reads it any time.
/// </summary>
public sealed class LetterTests(LetterApiFactory factory) : IClassFixture<LetterApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 2, 3];

    private sealed record AuthPayload(string AccessToken);

    /// <summary>20 Dec 2026, 12:00 Cairo: before the letters' year starts.</summary>
    private static readonly DateTime December2026 = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

    private async Task<HttpClient> SignInAsync(string email, string password = AthleteApiFactory.AthletePassword)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    /// <summary>A fresh athlete who is the only one in the pilot, on the calendar clock.</summary>
    private async Task<(Guid UserId, HttpClient Client)> PilotAsync(int? demoHours = null)
    {
        var (userId, email) = await factory.NewAthleteAsync();
        factory.Set(LetterSettings.PilotEmailsKey, email);
        factory.Set(LetterSettings.OpenToAllKey, null);
        factory.Set(LetterSettings.DemoHoursKey, demoHours?.ToString());
        factory.Set(LetterSettings.DemoMinutesKey, null);
        factory.Clock.UtcNow = December2026;
        return (userId, await SignInAsync(email));
    }

    private static async Task<JsonElement> MineAsync(HttpClient athlete) =>
        await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/letter");

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString();

    private async Task<string> UploadPhotoAsync(HttpClient athlete)
    {
        var upload = await OkAsync(athlete.PostAsJsonAsync("/api/v1/me/letter/photo-uploads",
            new { contentType = "image/jpeg", sizeBytes = Jpeg.Length }));
        return factory.Storage.SimulatePut(upload.GetProperty("uploadUrl").GetString()!, Jpeg, "image/jpeg");
    }

    [Fact]
    public async Task Only_pilot_athletes_have_letters_and_nobody_does_by_default()
    {
        var (_, email) = await factory.NewAthleteAsync();
        var athlete = await SignInAsync(email);
        factory.Clock.UtcNow = December2026;

        factory.Set(LetterSettings.PilotEmailsKey, null);
        factory.Set(LetterSettings.OpenToAllKey, null);
        Assert.False((await MineAsync(athlete)).GetProperty("enabled").GetBoolean());

        var refused = await athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "Dear 2027 me," });
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal("LETTER_NOT_AVAILABLE", await ErrorCodeAsync(refused));

        factory.Set(LetterSettings.PilotEmailsKey, "someone.else@nowhere.test");
        Assert.False((await MineAsync(athlete)).GetProperty("enabled").GetBoolean());

        factory.Set(LetterSettings.PilotEmailsKey, email.ToUpperInvariant());
        Assert.True((await MineAsync(athlete)).GetProperty("enabled").GetBoolean());

        factory.Set(LetterSettings.PilotEmailsKey, null);
        factory.Set(LetterSettings.OpenToAllKey, "true");
        Assert.True((await MineAsync(athlete)).GetProperty("enabled").GetBoolean());
        factory.Set(LetterSettings.OpenToAllKey, null);
    }

    [Fact]
    public async Task A_letter_is_written_sealed_counted_down_in_cairo_months_and_opened_on_31_december()
    {
        var (athleteId, athlete) = await PilotAsync();
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        var fresh = await MineAsync(athlete);
        Assert.Equal("NotStarted", fresh.GetProperty("state").GetString());
        Assert.True(fresh.GetProperty("canWrite").GetBoolean());
        Assert.Equal(2027, fresh.GetProperty("year").GetInt32());
        Assert.False(fresh.GetProperty("demo").GetBoolean());

        // Saved as it is written, photos and all.
        var photo = await UploadPhotoAsync(athlete);
        var draft = await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter",
            new { body = "Dear 2027 me,\nStay calm between points.", photoKeys = new[] { photo } }));
        Assert.Equal("Draft", draft.GetProperty("state").GetString());
        Assert.Equal("Dear 2027 me,\nStay calm between points.", draft.GetProperty("body").GetString());
        Assert.Equal(photo, draft.GetProperty("photos")[0].GetProperty("key").GetString());
        Assert.NotNull(draft.GetProperty("photos")[0].GetProperty("url").GetString());

        // Sealed: the athlete can no longer read or change it.
        var sealedLetter = await OkAsync(athlete.PostAsync("/api/v1/me/letter/seal", null));
        Assert.Equal("Sealed", sealedLetter.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, sealedLetter.GetProperty("body").ValueKind);
        Assert.Equal(0, sealedLetter.GetProperty("photos").GetArrayLength());
        Assert.False(sealedLetter.GetProperty("canWrite").GetBoolean());
        // Midnight 31 Dec in Cairo (UTC+2) is 22:00 UTC on the 30th.
        Assert.Equal(new DateTime(2027, 12, 30, 22, 0, 0, DateTimeKind.Utc),
            sealedLetter.GetProperty("opensAtUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(0, sealedLetter.GetProperty("filledMonths").GetInt32());
        Assert.Equal(12, sealedLetter.GetProperty("monthsLeft").GetInt32());

        // A second tap is harmless.
        Assert.Equal("Sealed", (await OkAsync(athlete.PostAsync("/api/v1/me/letter/seal", null))).GetProperty("state").GetString());

        var edit = await athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "changed" });
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        Assert.Equal("LETTER_SEALED", await ErrorCodeAsync(edit));
        Assert.Equal(HttpStatusCode.NotFound, (await athlete.DeleteAsync("/api/v1/me/letter")).StatusCode);

        // The coach reads it in full, sealed or not.
        var forCoach = await OkAsync(admin.GetAsync($"/api/v1/athletes/{athleteId}/letter"));
        Assert.Equal("Sealed", forCoach.GetProperty("state").GetString());
        Assert.Equal("Dear 2027 me,\nStay calm between points.", forCoach.GetProperty("body").GetString());
        Assert.Equal(1, forCoach.GetProperty("photos").GetArrayLength());

        // One step per calendar month in Cairo: 1 January 00:30 Cairo is still 31 December in UTC.
        factory.Clock.UtcNow = new DateTime(2026, 12, 31, 22, 30, 0, DateTimeKind.Utc);
        Assert.Equal(1, (await MineAsync(athlete)).GetProperty("filledMonths").GetInt32());

        factory.Clock.UtcNow = new DateTime(2027, 6, 15, 9, 0, 0, DateTimeKind.Utc);
        var june = await MineAsync(athlete);
        Assert.Equal(6, june.GetProperty("filledMonths").GetInt32());
        Assert.Equal(6, june.GetProperty("monthsLeft").GetInt32());

        // December: full, but still locked until the 31st.
        factory.Clock.UtcNow = new DateTime(2027, 12, 30, 21, 59, 0, DateTimeKind.Utc);
        var december = await MineAsync(athlete);
        Assert.Equal("Sealed", december.GetProperty("state").GetString());
        Assert.Equal(12, december.GetProperty("filledMonths").GetInt32());
        Assert.Equal(0, december.GetProperty("monthsLeft").GetInt32());
        Assert.Equal(JsonValueKind.Null, december.GetProperty("body").ValueKind);

        // 31 December: it opens, and the celebration plays once.
        factory.Clock.UtcNow = new DateTime(2027, 12, 30, 22, 0, 0, DateTimeKind.Utc);
        var opened = await MineAsync(athlete);
        Assert.Equal("Open", opened.GetProperty("state").GetString());
        Assert.Equal("Dear 2027 me,\nStay calm between points.", opened.GetProperty("body").GetString());
        Assert.True(opened.GetProperty("firstOpen").GetBoolean());

        var seen = await OkAsync(athlete.PostAsync("/api/v1/me/letter/opened", null));
        Assert.False(seen.GetProperty("firstOpen").GetBoolean());
        Assert.False((await MineAsync(athlete)).GetProperty("firstOpen").GetBoolean());
    }

    [Fact]
    public async Task On_the_demo_clock_a_letter_opens_twelve_hours_after_sealing_and_can_start_over()
    {
        var (_, athlete) = await PilotAsync(demoHours: 12);
        var sealedAt = December2026;

        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "Dear 2027 me," }));
        var sealedLetter = await OkAsync(athlete.PostAsync("/api/v1/me/letter/seal", null));
        Assert.True(sealedLetter.GetProperty("demo").GetBoolean());
        Assert.Equal(sealedAt.AddHours(12), sealedLetter.GetProperty("opensAtUtc").GetDateTime().ToUniversalTime());

        // One "month" an hour.
        factory.Clock.UtcNow = sealedAt.AddHours(6).AddMinutes(30);
        var halfway = await MineAsync(athlete);
        Assert.Equal(6, halfway.GetProperty("filledMonths").GetInt32());
        Assert.Equal(6, halfway.GetProperty("monthsLeft").GetInt32());

        factory.Clock.UtcNow = sealedAt.AddHours(12);
        var opened = await MineAsync(athlete);
        Assert.Equal("Open", opened.GetProperty("state").GetString());
        Assert.Equal("Dear 2027 me,", opened.GetProperty("body").GetString());

        // Switching the demo clock off does not move a letter already sealed on it.
        factory.Set(LetterSettings.DemoHoursKey, null);
        Assert.Equal("Open", (await MineAsync(athlete)).GetProperty("state").GetString());

        // Starting over is for the demo only.
        Assert.Equal(HttpStatusCode.NotFound, (await athlete.DeleteAsync("/api/v1/me/letter")).StatusCode);
        factory.Set(LetterSettings.DemoHoursKey, "12");
        Assert.Equal(HttpStatusCode.NoContent, (await athlete.DeleteAsync("/api/v1/me/letter")).StatusCode);
        Assert.Equal("NotStarted", (await MineAsync(athlete)).GetProperty("state").GetString());
        factory.Set(LetterSettings.DemoHoursKey, null);
    }

    [Fact]
    public async Task On_the_minute_demo_clock_a_letter_opens_twelve_minutes_after_sealing_even_with_hours_set()
    {
        var (_, athlete) = await PilotAsync(demoHours: 12);
        factory.Set(LetterSettings.DemoMinutesKey, "12");
        var sealedAt = December2026;

        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "Dear 2027 me," }));
        var sealedLetter = await OkAsync(athlete.PostAsync("/api/v1/me/letter/seal", null));
        Assert.True(sealedLetter.GetProperty("demo").GetBoolean());
        Assert.Equal(sealedAt.AddMinutes(12), sealedLetter.GetProperty("opensAtUtc").GetDateTime().ToUniversalTime());

        // One "month" a minute.
        factory.Clock.UtcNow = sealedAt.AddMinutes(3).AddSeconds(10);
        Assert.Equal(3, (await MineAsync(athlete)).GetProperty("filledMonths").GetInt32());

        factory.Clock.UtcNow = sealedAt.AddMinutes(12);
        Assert.Equal("Open", (await MineAsync(athlete)).GetProperty("state").GetString());

        // The minute clock alone also allows starting over.
        factory.Set(LetterSettings.DemoHoursKey, null);
        Assert.Equal(HttpStatusCode.NoContent, (await athlete.DeleteAsync("/api/v1/me/letter")).StatusCode);
        factory.Set(LetterSettings.DemoMinutesKey, null);
    }

    [Fact]
    public async Task An_empty_letter_cannot_be_sealed_and_photos_must_be_uploaded_here()
    {
        var (_, athlete) = await PilotAsync();

        var nothing = await athlete.PostAsync("/api/v1/me/letter/seal", null);
        Assert.Equal(HttpStatusCode.NotFound, nothing.StatusCode);
        Assert.Equal("LETTER_NOT_FOUND", await ErrorCodeAsync(nothing));

        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "   " }));
        var empty = await athlete.PostAsync("/api/v1/me/letter/seal", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        Assert.Equal("LETTER_EMPTY", await ErrorCodeAsync(empty));

        var forged = await athlete.PutAsJsonAsync("/api/v1/me/letter",
            new { body = "", photoKeys = new[] { $"letters/{Guid.NewGuid():N}.jpg" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
        Assert.Equal("LETTER_PHOTO_INVALID", await ErrorCodeAsync(forged));

        var tooMany = await athlete.PutAsJsonAsync("/api/v1/me/letter",
            new { body = "", photoKeys = Enumerable.Range(0, 6).Select(_ => $"letters/{Guid.NewGuid():N}.jpg").ToArray() });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);

        // A photo alone is a letter; removing it from the draft deletes it from storage.
        var photo = await UploadPhotoAsync(athlete);
        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "", photoKeys = new[] { photo } }));
        var other = await UploadPhotoAsync(athlete);
        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "", photoKeys = new[] { other } }));
        Assert.False(factory.Storage.Exists(photo));
        Assert.Equal("Sealed", (await OkAsync(athlete.PostAsync("/api/v1/me/letter/seal", null))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Letters_can_be_written_until_the_end_of_march_in_cairo()
    {
        var (_, athlete) = await PilotAsync();
        await OkAsync(athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "Dear 2027 me," }));

        // 31 March, 23:59 in Cairo (UTC+2): still open.
        factory.Clock.UtcNow = new DateTime(2027, 3, 31, 21, 59, 0, DateTimeKind.Utc);
        Assert.Equal("Draft", (await MineAsync(athlete)).GetProperty("state").GetString());

        factory.Clock.UtcNow = new DateTime(2027, 3, 31, 22, 0, 0, DateTimeKind.Utc);
        var closed = await MineAsync(athlete);
        Assert.Equal("Closed", closed.GetProperty("state").GetString());
        Assert.False(closed.GetProperty("canWrite").GetBoolean());

        var late = await athlete.PutAsJsonAsync("/api/v1/me/letter", new { body = "too late" });
        Assert.Equal("LETTER_WINDOW_CLOSED", await ErrorCodeAsync(late));
        Assert.Equal("LETTER_WINDOW_CLOSED", await ErrorCodeAsync(await athlete.PostAsync("/api/v1/me/letter/seal", null)));
    }

    [Fact]
    public async Task The_coach_gets_a_404_for_an_athlete_without_a_letter_and_athletes_cannot_read_others()
    {
        var (athleteId, athlete) = await PilotAsync();
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        var none = await admin.GetAsync($"/api/v1/athletes/{athleteId}/letter");
        Assert.Equal("LETTER_NOT_FOUND", await ErrorCodeAsync(none));
        Assert.Equal("ATHLETE_NOT_FOUND", await ErrorCodeAsync(await admin.GetAsync($"/api/v1/athletes/{Guid.NewGuid()}/letter")));

        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync($"/api/v1/athletes/{athleteId}/letter")).StatusCode);
    }

    [Fact]
    public async Task The_coach_sees_every_letter_in_one_list_with_who_wrote_it_and_where_it_stands()
    {
        var (sealedId, sealer) = await PilotAsync();
        await OkAsync(sealer.PutAsJsonAsync("/api/v1/me/letter", new { body = "Dear 2027 me", photoKeys = new[] { await UploadPhotoAsync(sealer) } }));
        await OkAsync(sealer.PostAsync("/api/v1/me/letter/seal", null));

        var (draftId, drafter) = await PilotAsync();
        await OkAsync(drafter.PutAsJsonAsync("/api/v1/me/letter", new { body = "Still thinking" }));

        var (untouchedId, _) = await PilotAsync();
        var admin = await SignInAsync(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        var list = await OkAsync(admin.GetAsync("/api/v1/letters"));
        Assert.Equal(2027, list.GetProperty("year").GetInt32());
        var letters = list.GetProperty("letters").EnumerateArray()
            .ToDictionary(x => x.GetProperty("athleteUserId").GetGuid());

        var sealedRow = letters[sealedId];
        Assert.Equal("Sealed", sealedRow.GetProperty("state").GetString());
        Assert.StartsWith("Letter ", sealedRow.GetProperty("athleteName").GetString());
        Assert.Equal(1, sealedRow.GetProperty("photoCount").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, sealedRow.GetProperty("sealedAtUtc").ValueKind);
        Assert.False(sealedRow.TryGetProperty("body", out _));

        Assert.Equal("Draft", letters[draftId].GetProperty("state").GetString());
        Assert.False(letters.ContainsKey(untouchedId));

        Assert.Equal(HttpStatusCode.Forbidden, (await drafter.GetAsync("/api/v1/letters")).StatusCode);
    }

    [Fact]
    public async Task The_cleanup_deletes_only_letters_sealed_on_the_demo_clock_and_its_dry_run_changes_nothing()
    {
        var (demoId, demo) = await PilotAsync();
        factory.Set(LetterSettings.DemoMinutesKey, "12");
        await OkAsync(demo.PutAsJsonAsync("/api/v1/me/letter", new { body = "demo", photoKeys = new[] { await UploadPhotoAsync(demo) } }));
        await OkAsync(demo.PostAsync("/api/v1/me/letter/seal", null));

        var (realId, real) = await PilotAsync();
        await OkAsync(real.PutAsJsonAsync("/api/v1/me/letter", new { body = "real" }));
        await OkAsync(real.PostAsync("/api/v1/me/letter/seal", null));

        async Task<bool> HasLetterAsync(Guid userId)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Letters.AnyAsync(x => x.AthleteUserId == userId);
        }

        Assert.Equal(0, await OperatorCommands.RunAsync(OperatorCommands.DeleteDemoLettersDryRun, factory.Services));
        Assert.True(await HasLetterAsync(demoId));

        Assert.Equal(0, await OperatorCommands.RunAsync(OperatorCommands.DeleteDemoLetters, factory.Services));
        Assert.False(await HasLetterAsync(demoId));
        Assert.True(await HasLetterAsync(realId));
    }
}
