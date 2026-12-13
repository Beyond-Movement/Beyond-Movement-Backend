using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture: these tests count the coach's quotes, so nothing else may add any.</summary>
public sealed class QuoteApiFactory : PurchaseApiFactory;

/// <summary>
/// The coach's quotes — <c>/api/v1/quotes</c> for the Admin, <c>/api/v1/me/quote</c> for the
/// athlete's Home ("Beyond Movement today").
/// </summary>
public sealed class QuoteTests(QuoteApiFactory factory) : IClassFixture<QuoteApiFactory>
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

    private async Task<HttpClient> AthleteAsync()
    {
        var (_, email) = await factory.NewAthleteAsync();
        return await SignInAsync(email, AthleteApiFactory.AthletePassword);
    }

    private static async Task<JsonElement> CreateAsync(HttpClient admin, string text, string? author, string? showOn = null)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/quotes", new { text, author, showOn });
        if (response.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"create {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string> AthleteSeesAsync(HttpClient athlete)
    {
        var quote = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/quote");
        Assert.Equal(["text", "author"], quote.EnumerateObject().Select(p => p.Name).ToArray());
        return quote.GetProperty("text").GetString()!;
    }

    [Fact]
    public async Task Every_athlete_sees_the_same_text_today_and_the_coach_sees_it_too()
    {
        var admin = await AdminAsync();
        var athlete = await AthleteAsync();
        var another = await AthleteAsync();

        // Nothing written yet: a built-in quote, the same for everyone.
        var builtIn = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes/today");
        Assert.Equal("BuiltIn", builtIn.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, builtIn.GetProperty("quoteId").ValueKind);
        Assert.Equal(builtIn.GetProperty("text").GetString(), await AthleteSeesAsync(athlete));
        Assert.Equal(builtIn.GetProperty("text").GetString(), await AthleteSeesAsync(another));
        var today = builtIn.GetProperty("date").GetString()!;

        var first = await CreateAsync(admin, "  Discipline beats motivation.  ", "  ");
        Assert.Equal("Discipline beats motivation.", first.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("author").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("showOn").ValueKind);
        await CreateAsync(admin, "Hard work beats talent.", "Tim Notke");

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes");
        Assert.Equal(
            ["Hard work beats talent.", "Discipline beats motivation."],
            list.EnumerateArray().Select(x => x.GetProperty("text").GetString()!).ToArray());

        // One of hers now, and the same one on every read, for every athlete.
        var rotation = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes/today");
        Assert.Equal("Rotation", rotation.GetProperty("source").GetString());
        var shown = rotation.GetProperty("text").GetString()!;
        Assert.Contains(shown, new[] { "Discipline beats motivation.", "Hard work beats talent." });
        for (var i = 0; i < 5; i++) Assert.Equal(shown, await AthleteSeesAsync(athlete));
        Assert.Equal(shown, await AthleteSeesAsync(another));

        // A riddle for tomorrow changes nothing today; one for today replaces the rotation.
        var tomorrow = DateOnly.Parse(today).AddDays(1).ToString("yyyy-MM-dd");
        var later = await CreateAsync(admin, "What has keys but no locks?", null, tomorrow);
        Assert.Equal(tomorrow, later.GetProperty("showOn").GetString());
        Assert.Equal(shown, await AthleteSeesAsync(athlete));

        var riddle = await CreateAsync(admin, "What gets wetter the more it dries?", null, today);
        var scheduled = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes/today");
        Assert.Equal("Scheduled", scheduled.GetProperty("source").GetString());
        Assert.Equal(riddle.GetProperty("id").GetGuid(), scheduled.GetProperty("quoteId").GetGuid());
        Assert.Equal("What gets wetter the more it dries?", await AthleteSeesAsync(athlete));
        Assert.Equal("What gets wetter the more it dries?", await AthleteSeesAsync(another));

        // Editing today's text is what athletes see next.
        var edit = await admin.PutAsJsonAsync($"/api/v1/quotes/{riddle.GetProperty("id").GetGuid()}",
            new { text = "A towel. Tomorrow: a new one.", showOn = today });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Equal("A towel. Tomorrow: a new one.", await AthleteSeesAsync(athlete));

        foreach (var item in new[] { first, later, riddle })
            await admin.DeleteAsync($"/api/v1/quotes/{item.GetProperty("id").GetGuid()}");
        var remaining = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes");
        foreach (var item in remaining.EnumerateArray())
            await admin.DeleteAsync($"/api/v1/quotes/{item.GetProperty("id").GetGuid()}");
    }

    [Fact]
    public async Task A_quote_can_be_rewritten_and_removed()
    {
        var admin = await AdminAsync();
        var quote = await CreateAsync(admin, "Old words", "Someone");
        var id = quote.GetProperty("id").GetGuid();

        var edit = await admin.PutAsJsonAsync($"/api/v1/quotes/{id}", new { text = "New words" });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var edited = await edit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("New words", edited.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("author").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/quotes/{id}")).StatusCode);

        var again = await admin.DeleteAsync($"/api/v1/quotes/{id}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Contains("QUOTE_NOT_FOUND", await again.Content.ReadAsStringAsync());

        var missing = await admin.PutAsJsonAsync($"/api/v1/quotes/{id}", new { text = "x" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_blank_or_overlong_quote_is_refused()
    {
        var admin = await AdminAsync();

        var blank = await admin.PostAsJsonAsync("/api/v1/quotes", new { text = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);

        var tooLong = await admin.PostAsJsonAsync("/api/v1/quotes", new { text = new string('a', 501) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task An_athlete_cannot_manage_quotes()
    {
        var athlete = await AthleteAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync("/api/v1/quotes")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await athlete.PostAsJsonAsync("/api/v1/quotes", new { text = "Mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await athlete.GetAsync("/api/v1/quotes/today")).StatusCode);
    }
}
