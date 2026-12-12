using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Reports;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// The coach's monthly report, against the dashboard's fixture: a Cairo coach on Thursday
/// 12 March 2026 with a known spread of sessions, and another coach's session that must never
/// count.
/// </summary>
public sealed class MonthlyReportTests(DashboardApiFactory factory) : IClassFixture<DashboardApiFactory>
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

    private async Task<(MonthlyReport Report, Guid CoachId)> ReadAsync(int year, int month)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var coachId = await db.Users.Where(x => x.Role == UserRole.Admin).Select(x => x.CoachId).SingleAsync();
        var reader = scope.ServiceProvider.GetRequiredService<MonthlyReportReader>();
        return (await reader.ReadAsync(coachId, year, month, CancellationToken.None), coachId);
    }

    [Fact]
    public async Task The_month_so_far_counts_this_coachs_sessions_and_nothing_else()
    {
        var (report, _) = await ReadAsync(2026, 3);

        Assert.True(report.MonthToDate);
        Assert.Equal(1, report.Sessions.Online);
        Assert.Equal(1, report.Sessions.FaceToFace);
        Assert.Equal(1, report.Sessions.Observations);
        Assert.Equal(1, report.Sessions.NoShows);
        Assert.Equal(75, report.Sessions.AttendanceRatePercent);

        // In the past but never marked: the 10 March one, the one that ended today, the one on now.
        Assert.Equal(3, report.Sessions.Unmarked);
        Assert.Equal(5, report.Sessions.StillToCome);

        // 60 + 90 + 45. The other coach's 600-minute session is not here.
        Assert.Equal(195, report.Current.MinutesCoached);
        Assert.Equal(3, report.Current.SessionsDelivered);
        Assert.Equal(1, report.Current.AthletesTrained);
        Assert.Equal(0, report.Previous.SessionsDelivered);

        var athlete = Assert.Single(report.Athletes);
        Assert.Equal("Dash Athlete", athlete.Athlete);
        Assert.Equal(3, athlete.Attended);
        Assert.Equal(1, athlete.NoShows);

        // Booked ahead, so not idle; never bought a package, so nothing to renew.
        Assert.Empty(report.Inactive);
        Assert.Empty(report.Renewals);

        Assert.Contains(report.Highlights, x => x.StartsWith("You delivered 3 sessions (3.3 hours) to 1 athlete"));
        Assert.Contains(report.Highlights, x => x.StartsWith("Needs attention: 3 past sessions"));
    }

    [Fact]
    public async Task A_finished_month_is_not_month_to_date()
    {
        var (report, _) = await ReadAsync(2026, 1);

        Assert.False(report.MonthToDate);
        Assert.Equal(1, report.Current.SessionsDelivered);
        Assert.Equal(30, report.Current.MinutesCoached);
    }

    [Fact]
    public async Task The_coach_opens_this_months_report_from_a_signed_link()
    {
        var admin = await AdminAsync();

        var link = await admin.GetFromJsonAsync<JsonElement>("/api/v1/reports/monthly/link");
        Assert.Equal("2026-03", link.GetProperty("month").GetString());
        var path = link.GetProperty("pagePath").GetString()!;

        // The browser opens it with no sign-in.
        var page = await factory.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("March 2026", html);
        Assert.Contains("Month so far", html);
        Assert.Contains("Save as PDF", html);
        Assert.Contains("Dash Athlete", html);
        Assert.DoesNotContain("Foreign", html);

        var tampered = await factory.CreateClient().GetAsync(path.Replace("2026-03", "2026-02"));
        Assert.Equal(HttpStatusCode.NotFound, tampered.StatusCode);
    }

    [Fact]
    public async Task The_export_button_opens_this_months_report_as_an_excel_file()
    {
        var admin = await AdminAsync();
        var link = await admin.GetFromJsonAsync<JsonElement>("/api/v1/reports/monthly/link");
        var path = link.GetProperty("path").GetString()!;
        Assert.Contains("/2026-03.xlsx?", path);

        var file = await factory.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(MonthlyReportExcel.ContentType, file.Content.Headers.ContentType!.MediaType);
        Assert.Contains("Beyond-Movement-Report-2026-03.xlsx", file.Content.Headers.ContentDisposition!.ToString());

        using var book = new XLWorkbook(await file.Content.ReadAsStreamAsync());
        Assert.Equal(
            ["Summary", "Money", "Sessions", "All sessions", "Athletes", "Observations"],
            book.Worksheets.Select(x => x.Name).ToArray());

        // Every session of the month, this coach's only: 3 attended, 1 no-show, 1 cancelled,
        // 3 past but unmarked, 5 still to come.
        var sessions = book.Worksheet("All sessions");
        Assert.Equal(13, sessions.RowsUsed().Count() - 1);
        Assert.Equal(3, sessions.Column(5).CellsUsed().Count(x => x.GetString() == "Attended"));
        Assert.Equal(3, sessions.Column(5).CellsUsed().Count(x => x.GetString() == "Not marked yet"));

        var summary = book.Worksheet("Summary");
        var delivered = summary.RowsUsed().Single(x => x.Cell(1).GetString() == "Sessions delivered");
        Assert.Equal(3, delivered.Cell(2).GetValue<int>());
    }

    [Fact]
    public async Task A_future_month_is_refused_and_athletes_have_no_report()
    {
        var admin = await AdminAsync();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.GetAsync("/api/v1/reports/monthly/link?month=2026-04")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.GetAsync("/api/v1/reports/monthly/link?month=March")).StatusCode);

        var athlete = await SignInAsync(factory.AthleteEmail, AthleteApiFactory.AthletePassword);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await athlete.GetAsync("/api/v1/reports/monthly/link")).StatusCode);
    }

    [Fact]
    public async Task On_the_first_the_coach_is_emailed_last_months_report()
    {
        using var scope = factory.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<MonthlyReportJob>();

        Assert.Equal(1, await job.RunAsync(CancellationToken.None));

        // The fixture's clock is in March, so "last month" is February.
        var email = Assert.Single(factory.Services.GetRequiredService<TestEmailOutbox>().Messages,
            x => x.Subject == "Your February 2026 report — Beyond Movement");
        Assert.Equal(ApiFactory.AdminEmail, email.To);
        Assert.Contains("February 2026", email.HtmlBody);
        Assert.DoesNotContain("Save as PDF", email.HtmlBody);

        // The report itself, as Excel.
        var attachment = Assert.Single(email.Attachments!);
        Assert.Equal("Beyond-Movement-Report-2026-02.xlsx", attachment.FileName);
        Assert.Equal(MonthlyReportExcel.ContentType, attachment.ContentType);
        using var book = new XLWorkbook(new MemoryStream(attachment.Content));
        Assert.Contains("February 2026", book.Worksheet("Summary").Cell(1, 1).GetString());
    }

    [Fact]
    public async Task The_coach_can_email_this_months_report_to_themselves()
    {
        var admin = await AdminAsync();

        var response = await admin.PostAsync("/api/v1/reports/monthly/email", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Contains(factory.Services.GetRequiredService<TestEmailOutbox>().Messages,
            x => x.Subject == "Your March 2026 report so far — Beyond Movement" && x.To == ApiFactory.AdminEmail);
    }
}
