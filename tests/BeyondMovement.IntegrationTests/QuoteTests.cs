using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own fixture: these tests count the coach's quotes, so nothing else may add any.</summary>
public sealed class QuoteApiFactory : PurchaseApiFactory;

/// <summary>
/// The coach's quotes — <c>/api/v1/quotes</c> for the Admin, <c>/api/v1/me/quote</c> for the
/// athlete's Home.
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

    private static async Task<JsonElement> CreateAsync(HttpClient admin, string text, string? author)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/quotes", new { text, author });
        if (response.StatusCode != HttpStatusCode.Created)
            Assert.Fail($"create {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task The_coach_writes_quotes_and_the_athlete_sees_one_of_them()
    {
        var admin = await AdminAsync();
        var athlete = await AthleteAsync();

        // Nothing written yet: the Home shows nothing.
        var none = await athlete.GetAsync("/api/v1/me/quote");
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);

        var first = await CreateAsync(admin, "  Discipline beats motivation.  ", "  ");
        Assert.Equal("Discipline beats motivation.", first.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("author").ValueKind);

        await CreateAsync(admin, "Hard work beats talent.", "Tim Notke");

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes");
        Assert.Equal(
            ["Hard work beats talent.", "Discipline beats motivation."],
            list.EnumerateArray().Select(x => x.GetProperty("text").GetString()!).ToArray());

        var texts = new HashSet<string?>();
        for (var i = 0; i < 30; i++)
        {
            var quote = await athlete.GetFromJsonAsync<JsonElement>("/api/v1/me/quote");
            Assert.Equal(["text", "author"], quote.EnumerateObject().Select(p => p.Name).ToArray());
            texts.Add(quote.GetProperty("text").GetString());
        }

        // Random, so both turn up over thirty reads (a 1 in 2^29 chance of a false failure).
        Assert.Equal(2, texts.Count);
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
    }
}
