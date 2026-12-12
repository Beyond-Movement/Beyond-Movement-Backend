using System.Security.Claims;
using System.Text;
using BeyondMovement.Api.Reports;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

public sealed record MonthlyReportLinkResponse(string Path, string PagePath, string Month);

/// <summary>
/// The coach's monthly report: a signed page to open in the browser (and print to PDF), and an
/// email copy. The same report is emailed by <see cref="MonthlyReportJob"/> on the 1st.
/// </summary>
public static class ReportEndpoints
{
    private const string ProblemJson = "application/problem+json";

    private static readonly Error BadMonth = new(
        ApiErrorCodes.ValidationFailed,
        "month must be YYYY-MM, and not in the future.",
        StatusCodes.Status400BadRequest);

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var reports = app.MapGroup("/api/v1/reports/monthly")
            .WithTags("Reports")
            .RequireAuthorization("AdminOnly");

        reports.MapGet("/link", Link)
            .WithName("GetMonthlyReportLink")
            .WithSummary("Links that open the monthly report: the Excel file, or a web page.")
            .WithDescription(
                "Returns { path, pagePath, month }: API paths, valid for a day. path is the report as " +
                "an Excel workbook (.xlsx); pagePath is the same report as a web page with a Save as " +
                "PDF / Print button. Prefix either with the API's address and open it in the browser. " +
                "month is YYYY-MM and defaults to the coach's current month, " +
                "which is then the month SO FAR. A future month is 400 VALIDATION_FAILED. The page " +
                "needs no sign-in, which is why the link is signed and short-lived.")
            .Produces<MonthlyReportLinkResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        reports.MapPost("/email", Email)
            .WithName("EmailMonthlyReport")
            .WithSummary("Email the monthly report to the signed-in coach.")
            .WithDescription(
                "The same email the 1st-of-the-month job sends, on demand. month as for /link. " +
                "204 once the email provider has accepted it.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        app.MapGet("/api/v1/reports/monthly/{month}.xlsx", Workbook)
            .AllowAnonymous()
            .WithTags("Reports")
            .WithName("GetMonthlyReportWorkbook")
            .WithSummary("The Excel file behind a monthly report link. Signed; no sign-in.")
            .Produces(StatusCodes.Status200OK, contentType: MonthlyReportExcel.ContentType)
            .Produces(StatusCodes.Status404NotFound);

        app.MapGet("/api/v1/reports/monthly/{month}.html", Page)
            .AllowAnonymous()
            .WithTags("Reports")
            .WithName("GetMonthlyReportPage")
            .WithSummary("The page behind a monthly report link. Signed; no sign-in.")
            .Produces(StatusCodes.Status200OK, contentType: "text/html")
            .Produces(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> Link(
        MonthlyReportReader reader, MonthlyReportLinks links, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct, string? month = null)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var resolved = await ResolveMonthAsync(reader, coachId, month, ct);
        if (resolved is not { } m) return BadMonth.ToProblem(http);

        return Results.Ok(new MonthlyReportLinkResponse(
            links.LinkPath(coachId, m.Year, m.Month, clock.UtcNow),
            links.LinkPath(coachId, m.Year, m.Month, clock.UtcNow, "html"),
            MonthlyReportLinks.MonthKey(m.Year, m.Month)));
    }

    private static async Task<IResult> Email(
        MonthlyReportReader reader, MonthlyReportJob job, AppDbContext db,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct, string? month = null)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();

        var resolved = await ResolveMonthAsync(reader, coachId, month, ct);
        if (resolved is not { } m) return BadMonth.ToProblem(http);

        var to = await db.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => x.Email).SingleAsync(ct);
        try
        {
            await job.SendAsync(coachId, to, m.Year, m.Month, ct);
        }
        catch (EmailDeliveryException)
        {
            return new Error(ApiErrorCodes.ReportEmailFailed, "The report could not be emailed. Try again.", 503).ToProblem(http);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> Workbook(
        string month, Guid coach, long exp, string? sig, MonthlyReportReader reader,
        MonthlyReportLinks links, IClock clock, HttpContext http, CancellationToken ct)
    {
        if (MonthlyReportLinks.ParseMonth(month) is not { } m
            || !links.IsValid(coach, month, exp, sig, clock.UtcNow))
            return Results.NotFound();

        var report = await reader.ReadAsync(coach, m.Year, m.Month, ct);

        // Inline, not a download: the app opens this in iOS's in-app browser, which cannot save
        // an attachment but previews a spreadsheet and offers Share / Save to Files.
        http.Response.Headers.ContentDisposition =
            $"inline; filename=\"{MonthlyReportExcel.FileName(m.Year, m.Month)}\"";
        http.Response.Headers.CacheControl = "no-store";
        return Results.Bytes(MonthlyReportExcel.Build(report), MonthlyReportExcel.ContentType);
    }

    private static async Task<IResult> Page(
        string month, Guid coach, long exp, string? sig, MonthlyReportReader reader,
        MonthlyReportLinks links, IClock clock, HttpContext http, CancellationToken ct)
    {
        // A bad, expired or tampered link is simply not found.
        if (MonthlyReportLinks.ParseMonth(month) is not { } m
            || !links.IsValid(coach, month, exp, sig, clock.UtcNow))
            return Results.NotFound();

        var report = await reader.ReadAsync(coach, m.Year, m.Month, ct);
        var current = await reader.CurrentMonthAsync(coach, ct);
        var previous = new DateTime(m.Year, m.Month, 1).AddMonths(-1);
        var next = new DateTime(m.Year, m.Month, 1).AddMonths(1);
        var hasNext = (next.Year, next.Month).CompareTo(current) <= 0;

        var html = MonthlyReportRenderer.Html(report, new MonthlyReportRenderer.PageLinks(
            links.LinkPath(coach, previous.Year, previous.Month, clock.UtcNow, "html"),
            hasNext ? links.LinkPath(coach, next.Year, next.Month, clock.UtcNow, "html") : null));

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Robots-Tag"] = "noindex";
        return Results.Bytes(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
    }

    /// <summary>The requested month, or the coach's current one; null when malformed or future.</summary>
    private static async Task<(int Year, int Month)?> ResolveMonthAsync(
        MonthlyReportReader reader, Guid coachId, string? month, CancellationToken ct)
    {
        var current = await reader.CurrentMonthAsync(coachId, ct);
        if (string.IsNullOrEmpty(month)) return current;

        var parsed = MonthlyReportLinks.ParseMonth(month);
        return parsed is { } m && m.CompareTo(current) <= 0 ? m : null;
    }
}
