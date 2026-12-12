using System.Globalization;
using System.Net;
using System.Text;

namespace BeyondMovement.Api.Reports;

public static class MonthlyReportFormat
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>Piastres as pounds: "EGP 1,250", or "EGP 1,250.50" when there are piastres.</summary>
    public static string Money(long minor)
    {
        var sign = minor < 0 ? "-" : "";
        var abs = Math.Abs(minor);
        return abs % 100 == 0
            ? $"{sign}EGP {(abs / 100).ToString("N0", En)}"
            : $"{sign}EGP {(abs / 100m).ToString("N2", En)}";
    }

    public static string Hours(int minutes)
    {
        var hours = minutes / 60.0;
        var text = hours % 1 == 0 ? hours.ToString("N0", En) : hours.ToString("0.#", En);
        return $"{text} {(hours == 1 ? "hour" : "hours")}";
    }

    public static string MonthName(int year, int month, int offset = 0)
    {
        var date = new DateTime(year, month, 1).AddMonths(offset);
        return date.ToString("MMMM", En);
    }

    public static string MonthTitle(int year, int month) =>
        new DateTime(year, month, 1).ToString("MMMM yyyy", En);
}

/// <summary>
/// The report as one HTML document. Written for email first — tables and inline styles, which
/// every mail app renders — so the same page serves the monthly email and the in-app export,
/// where the browser's Print turns it into a PDF.
/// </summary>
public static class MonthlyReportRenderer
{
    private const string Primary = "#3E4DA1";
    private const string Soft = "#D5EFFA";
    private const string Ink = "#20233A";
    private const string Muted = "#666A7D";
    private const string Border = "#E4E6EF";
    private const string Good = "#278A5B";
    private const string Bad = "#BA1A1A";
    private const string Font = "-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    /// <summary>Links for the browser version's toolbar; none in the email.</summary>
    public sealed record PageLinks(string? PreviousMonth, string? NextMonth);

    public static string Html(MonthlyReport r, PageLinks? page = null)
    {
        var title = $"Monthly Report — {MonthlyReportFormat.MonthTitle(r.Year, r.Month)}";
        var previousName = MonthlyReportFormat.MonthName(r.Year, r.Month, -1);
        var h = new StringBuilder();

        h.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append($"<title>{E(title)}</title>")
            .Append("<style>@media print { .no-print { display:none !important; } body { background:#fff !important; } } @page { margin: 14mm; }</style>")
            .Append("</head>");
        h.Append($"""
            <body style="margin:0;padding:0;background:#F8FAFC;font-family:{Font};color:{Ink};">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#F8FAFC;">
            <tr><td align="center" style="padding:12px 4px;">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:680px;background:#fff;border:1px solid {Border};border-radius:12px;">
            """);

        if (page is not null)
        {
            h.Append($"""
                <tr class="no-print"><td style="padding:12px 14px;border-bottom:1px solid {Border};font-size:14px;">
                {(page.PreviousMonth is null ? "" : $"<a href=\"{E(page.PreviousMonth)}\" style=\"color:{Primary};text-decoration:none;\">&larr; {E(previousName)}</a>")}
                <button onclick="window.print()" style="float:right;background:{Primary};color:#fff;border:0;border-radius:8px;padding:8px 14px;font-size:14px;font-weight:600;">Save as PDF / Print</button>
                {(page.NextMonth is null ? "" : $"<a href=\"{E(page.NextMonth)}\" style=\"color:{Primary};text-decoration:none;margin-left:16px;\">{E(MonthlyReportFormat.MonthName(r.Year, r.Month, 1))} &rarr;</a>")}
                </td></tr>
                """);
        }

        var generated = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(r.GeneratedAtUtc, DateTimeKind.Utc), Zone(r.TimeZone));
        h.Append($"""
            <tr><td style="padding:24px 14px 8px;">
              <div style="font-size:13px;color:{Muted};letter-spacing:.04em;text-transform:uppercase;">Beyond Movement · Monthly Report</div>
              <div style="font-size:26px;font-weight:800;color:{Primary};margin-top:4px;">{E(MonthlyReportFormat.MonthTitle(r.Year, r.Month))}</div>
              <div style="font-size:13px;color:{Muted};margin-top:4px;">
                {E(r.CoachName)} · {(r.MonthToDate ? "Month so far, " : "")}generated {generated.ToString("d MMM yyyy, h:mm tt", CultureInfo.InvariantCulture)}
              </div>
            </td></tr>
            """);

        // Headline numbers.
        var c = r.Current;
        var p = r.Previous;
        h.Append("<tr><td style=\"padding:12px 9px;\"><div style=\"font-size:0;\">");
        Tile(h, "Income", MonthlyReportFormat.Money(c.IncomeMinor), Delta(c.IncomeMinor, p.IncomeMinor, previousName));
        Tile(h, "Expenses", MonthlyReportFormat.Money(c.ExpensesMinor), Delta(c.ExpensesMinor, p.ExpensesMinor, previousName, upIsGood: false));
        Tile(h, "Net", MonthlyReportFormat.Money(c.NetMinor), Delta(c.NetMinor, p.NetMinor, previousName));
        Tile(h, "Sessions delivered", c.SessionsDelivered.ToString(CultureInfo.InvariantCulture), Delta(c.SessionsDelivered, p.SessionsDelivered, previousName));
        Tile(h, "Hours coached", MonthlyReportFormat.Hours(c.MinutesCoached).Split(' ')[0], Delta(c.MinutesCoached, p.MinutesCoached, previousName));
        Tile(h, "Athletes trained", c.AthletesTrained.ToString(CultureInfo.InvariantCulture), Delta(c.AthletesTrained, p.AthletesTrained, previousName));
        Tile(h, "Packages sold", c.PackagesSold.ToString(CultureInfo.InvariantCulture), Delta(c.PackagesSold, p.PackagesSold, previousName));
        Tile(h, "New athletes", c.NewAthletes.ToString(CultureInfo.InvariantCulture), Delta(c.NewAthletes, p.NewAthletes, previousName));
        Tile(h, "Athletes on the roster", r.Roster.Total.ToString(CultureInfo.InvariantCulture),
            r.Roster.Paused > 0 ? ($"{r.Roster.Active} active · {r.Roster.Paused} paused", Muted) : ($"{r.Roster.Active} active", Muted));
        h.Append("</div></td></tr>");

        // Highlights.
        Section(h, "Highlights");
        h.Append($"<tr><td style=\"padding:0 14px 8px;\"><ul style=\"margin:0;padding-left:20px;font-size:15px;line-height:1.55;\">");
        foreach (var line in r.Highlights)
        {
            var attention = line.StartsWith("Needs attention", StringComparison.Ordinal);
            h.Append($"<li style=\"margin:4px 0;{(attention ? $"color:{Bad};" : "")}\">{E(line)}</li>");
        }
        h.Append("</ul></td></tr>");

        // Money.
        Section(h, "Money");
        Table(h, "Income by package", ["Package", "Sold", "Amount"],
            r.PackageSales.Select(x => new[] { x.Package, N(x.Sold), MonthlyReportFormat.Money(x.AmountMinor) }),
            "No payments received this month.",
            footer: r.PackageSales.Count > 1 ? ["Total", N(c.PackagesSold), MonthlyReportFormat.Money(c.IncomeMinor)] : null);
        Table(h, "Payments still waiting (as of today)", ["Athlete", "Package", "Amount", "Since"],
            r.PendingPayments.Select(x => new[]
            {
                x.Athlete, x.Package, MonthlyReportFormat.Money(x.AmountMinor),
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(x.RequestedAtUtc, DateTimeKind.Utc), Zone(r.TimeZone))
                    .ToString("d MMM", CultureInfo.InvariantCulture)
            }),
            "Nothing waiting. Every payment is in.");
        Table(h, "Expenses", ["Date", "What", "Amount"],
            r.Expenses.Select(x => new[] { x.On.ToString("d MMM", CultureInfo.InvariantCulture), x.Title, MonthlyReportFormat.Money(x.AmountMinor) }),
            "No expenses recorded this month.",
            footer: r.Expenses.Count > 1 ? ["Total", "", MonthlyReportFormat.Money(c.ExpensesMinor)] : null);

        // Sessions.
        var s = r.Sessions;
        Section(h, "Sessions");
        Table(h, "Delivered", ["Type", "Sessions", "Hours"],
            [
                ["Face-to-face", N(s.FaceToFace), MonthlyReportFormat.Hours(s.FaceToFaceMinutes)],
                ["Online", N(s.Online), MonthlyReportFormat.Hours(s.OnlineMinutes)],
                ["Observations", N(s.Observations), MonthlyReportFormat.Hours(s.ObservationMinutes)]
            ],
            "",
            footer: ["Total", N(s.Delivered), MonthlyReportFormat.Hours(c.MinutesCoached)]);

        var ch = r.Changes;
        Table(h, "Bookings and changes", ["", "Count"],
            new List<string[]>
            {
                new[] { "Sessions booked this month", N(ch.Bookings) },
                new[] { "No-shows", N(s.NoShows) },
                new[] { "Attendance rate", s.AttendanceRatePercent is { } rate ? $"{rate}%" : "—" },
                new[] { "Cancelled by athletes", ch.LateAthleteCancellations > 0 ? $"{N(ch.AthleteCancellations)} ({N(ch.LateAthleteCancellations)} late)" : N(ch.AthleteCancellations) },
                new[] { "Cancelled by you", N(ch.CoachCancellations) },
                new[] { "Rescheduled by athletes", N(ch.AthleteReschedules) },
                new[] { "Rescheduled by you", N(ch.CoachReschedules) },
                new[] { "Past sessions not marked yet", N(s.Unmarked) },
            }.Concat(r.MonthToDate ? [new[] { "Still to come this month", N(s.StillToCome) }] : []),
            "");
        if (r.Weekdays.Count > 0)
            Table(h, "Busiest days", ["Day", "Sessions"], r.Weekdays.Select(x => new[] { x.Label, N(x.Count) }), "");
        if (r.Locations.Count > 0)
            Table(h, "Where sessions happened", ["Location", "Sessions"], r.Locations.Select(x => new[] { x.Label, N(x.Count) }), "");

        // Athletes.
        Section(h, "Athletes");
        Table(h, "Who trained", ["Athlete", "Sessions", "Hours", "No-shows", "Cancelled", "Sessions left"],
            r.Athletes.Select(x => new[]
            {
                x.Athlete, N(x.Attended), MonthlyReportFormat.Hours(x.Minutes).Split(' ')[0], N(x.NoShows), N(x.Cancellations),
                x.SessionsLeft is { } left ? N(left) : "No package"
            }),
            "No sessions delivered this month.");
        if (r.NewAthletes.Count > 0)
            Table(h, "New athletes", ["Athlete"], r.NewAthletes.Select(x => new[] { x }), "");
        Table(h, "Due to renew", ["Athlete", "Package"],
            r.Renewals.Select(x => new[] { x.Athlete, x.Situation }),
            "Nobody is about to run out of sessions.");
        Table(h, "Haven't trained this month (nothing booked)", ["Athlete"],
            r.Inactive.Select(x => new[] { x }),
            "Every active athlete trained or has a session booked.");

        // Observations.
        var o = r.Observations;
        Section(h, "Observation requests");
        Table(h, "", ["Requested", "Confirmed", "Declined", "Waiting"],
            [[N(o.Requested), N(o.Confirmed), N(o.Declined), N(o.Waiting)]], "");

        h.Append($"""
            <tr><td style="padding:16px 14px 24px;font-size:12px;color:{Muted};border-top:1px solid {Border};">
              Times and dates are in {E(r.TimeZone)}. Sessions count in the month they were scheduled,
              payments in the month they were received, and expenses on their receipt date.
            </td></tr>
            </table></td></tr></table></body></html>
            """);
        return h.ToString();
    }

    /// <summary>The email's plain-text part: the highlights alone.</summary>
    public static string PlainText(MonthlyReport r) =>
        $"Monthly Report — {MonthlyReportFormat.MonthTitle(r.Year, r.Month)}\n\n" +
        string.Join("\n", r.Highlights.Select(x => $"- {x}")) +
        "\n\nOpen this email in a mail app that shows HTML for the full report.";

    private static void Section(StringBuilder h, string title) =>
        h.Append($"<tr><td style=\"padding:20px 14px 8px;\"><div style=\"font-size:19px;font-weight:800;color:{Primary};border-bottom:2px solid {Soft};padding-bottom:6px;\">{E(title)}</div></td></tr>");

    /// <summary>
    /// Inline blocks rather than table cells, so they wrap: three to a row on a computer, two on
    /// a phone, in mail apps as well as the browser.
    /// </summary>
    private static void Tile(StringBuilder h, string label, string value, (string Text, string Color) delta) =>
        h.Append($"""
            <div style="display:inline-block;vertical-align:top;width:31%;min-width:150px;box-sizing:border-box;padding:5px;">
              <div style="background:{Soft};border-radius:10px;padding:12px;min-height:74px;">
                <div style="font-size:12px;color:{Muted};">{E(label)}</div>
                <div style="font-size:20px;font-weight:800;color:{Ink};margin-top:2px;white-space:nowrap;">{E(value)}</div>
                <div style="font-size:12px;color:{delta.Color};margin-top:2px;">{E(delta.Text)}</div>
              </div>
            </div>
            """);

    private static (string, string) Delta(long now, long before, string previousMonth, bool upIsGood = true)
    {
        if (now == before) return ($"same as {previousMonth}", Muted);
        if (before == 0) return ($"none in {previousMonth}", Muted);
        var percent = (int)Math.Round(100.0 * (now - before) / Math.Abs(before));
        var up = now > before;
        return ($"{(up ? "▲" : "▼")} {Math.Abs(percent)}% vs {previousMonth}", up == upIsGood ? Good : Bad);
    }

    private static void Table(
        StringBuilder h, string caption, string[] headers, IEnumerable<string[]> rows, string empty,
        string[]? footer = null)
    {
        var list = rows.ToList();
        h.Append("<tr><td style=\"padding:4px 14px 12px;\">");
        if (caption.Length > 0)
            h.Append($"<div style=\"font-size:15px;font-weight:700;margin:6px 0;\">{E(caption)}</div>");
        if (list.Count == 0)
        {
            h.Append($"<div style=\"font-size:14px;color:{Muted};\">{E(empty)}</div></td></tr>");
            return;
        }

        h.Append($"<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;font-size:{(headers.Length > 4 ? 12 : 14)}px;\"><tr>");
        for (var i = 0; i < headers.Length; i++)
            h.Append($"<th align=\"{(i == 0 ? "left" : "right")}\" style=\"padding:6px 3px;color:{Muted};font-weight:600;border-bottom:1px solid {Border};\">{E(headers[i])}</th>");
        h.Append("</tr>");
        foreach (var row in list)
        {
            h.Append("<tr>");
            for (var i = 0; i < row.Length; i++)
                h.Append($"<td align=\"{(i == 0 ? "left" : "right")}\" style=\"padding:6px 3px;border-bottom:1px solid {Border};\">{E(row[i])}</td>");
            h.Append("</tr>");
        }
        if (footer is not null)
        {
            h.Append("<tr>");
            for (var i = 0; i < footer.Length; i++)
                h.Append($"<td align=\"{(i == 0 ? "left" : "right")}\" style=\"padding:6px 3px;font-weight:800;\">{E(footer[i])}</td>");
            h.Append("</tr>");
        }
        h.Append("</table></td></tr>");
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string E(string value) => WebUtility.HtmlEncode(value);

    private static TimeZoneInfo Zone(string id) => Dashboard.DashboardPeriods.Resolve(id);
}
