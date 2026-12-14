using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;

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

    /// <summary>The coach's own layout: a header row, Content, then the riddle's answer.</summary>
    private static byte[] Sheet(params (string Content, string? Answer)[] rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Beyond Movement Today");
        sheet.Cell(1, 1).Value = "Content";
        sheet.Cell(1, 2).Value = "Riddle answer (for you only)";
        for (var i = 0; i < rows.Length; i++)
        {
            sheet.Cell(i + 2, 1).Value = rows[i].Content;
            if (rows[i].Answer is { } answer) sheet.Cell(i + 2, 2).Value = answer;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] bytes, string name = "today.xlsx")
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(file, "file", name);
        return await client.PostAsync("/api/v1/quotes/import", form);
    }

    [Fact]
    public async Task The_coach_uploads_her_sheet_and_riddle_answers_stay_hers()
    {
        var admin = await AdminAsync();
        var athlete = await AthleteAsync();

        const string quote =
            "\"I don't think limits.\" — Usain Bolt\r\n\r\nWhat can you learn from this quote? Message your coach for a quick reflection on it!";
        const string riddle = "What has a neck but no head?\n\nMessage your coach with your answer.";
        var bytes = Sheet(
            (quote, null),
            (riddle, "A bottle"),
            ("", null),
            (new string('a', 501), null),
            ("  what has a NECK but no head?\n\nMessage your coach with your answer.  ", "Twice"));

        var upload = await UploadAsync(admin, bytes);
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var result = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, result.GetProperty("added").GetInt32());
        Assert.Equal(1, result.GetProperty("alreadyThere").GetInt32());
        var problem = Assert.Single(result.GetProperty("problems").EnumerateArray());
        Assert.Equal(5, problem.GetProperty("row").GetInt32());

        // In the rotation, in sheet order, line breaks kept, the answer kept for the coach.
        var list = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes")).EnumerateArray().ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal(riddle, list[0].GetProperty("text").GetString());
        Assert.Equal("A bottle", list[0].GetProperty("answer").GetString());
        Assert.Equal(quote.Replace("\r\n", "\n"), list[1].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, list[1].GetProperty("answer").ValueKind);
        Assert.All(list, x => Assert.Equal(JsonValueKind.Null, x.GetProperty("showOn").ValueKind));

        // The same sheet again adds nothing.
        var again = await (await UploadAsync(admin, bytes)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, again.GetProperty("added").GetInt32());
        Assert.Equal(3, again.GetProperty("alreadyThere").GetInt32());

        // Today's riddle: the coach sees its answer, the athlete only the riddle.
        var today = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes/today")).GetProperty("date").GetString();
        var dated = await admin.PostAsJsonAsync("/api/v1/quotes",
            new { text = "What has hands but can't clap?", answer = " A clock ", showOn = today });
        Assert.Equal(HttpStatusCode.Created, dated.StatusCode);
        var coachSees = await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes/today");
        Assert.Equal("A clock", coachSees.GetProperty("answer").GetString());
        Assert.Equal("What has hands but can't clap?", await AthleteSeesAsync(athlete));

        foreach (var item in (await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes")).EnumerateArray())
            await admin.DeleteAsync($"/api/v1/quotes/{item.GetProperty("id").GetGuid()}");
    }

    [Fact]
    public async Task A_sheet_without_headers_is_read_from_the_first_row()
    {
        var admin = await AdminAsync();
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Sheet1");
        sheet.Cell(1, 1).Value = "What can you catch but not throw?";
        sheet.Cell(1, 2).Value = "A cold";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        var result = await (await UploadAsync(admin, stream.ToArray())).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, result.GetProperty("added").GetInt32());
        var item = Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/v1/quotes")).EnumerateArray());
        Assert.Equal("A cold", item.GetProperty("answer").GetString());
        await admin.DeleteAsync($"/api/v1/quotes/{item.GetProperty("id").GetGuid()}");
    }

    [Fact]
    public async Task Only_an_excel_sheet_from_the_coach_is_accepted()
    {
        var admin = await AdminAsync();
        var notASheet = await UploadAsync(admin, "Content,Answer\nHi,There"u8.ToArray(), "today.csv");
        Assert.Equal(HttpStatusCode.BadRequest, notASheet.StatusCode);
        Assert.Contains("VALIDATION_FAILED", await notASheet.Content.ReadAsStringAsync());

        var athlete = await AthleteAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(athlete, Sheet(("Mine", null)))).StatusCode);
    }
}
