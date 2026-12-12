using ClosedXML.Excel;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// The monthly report as an Excel workbook: a summary sheet first, then one sheet per subject,
/// and the month's full session list for the coach to sort and filter. Money is written as real
/// numbers in pounds, so the coach's own formulas work on it.
/// </summary>
public static class MonthlyReportExcel
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string MoneyFormat = "\"EGP \"#,##0";
    private const string DateFormat = "ddd d mmm yyyy";
    private const string DateTimeFormat = "ddd d mmm yyyy, h:mm AM/PM";
    private static readonly XLColor Primary = XLColor.FromHtml("#3E4DA1");
    private static readonly XLColor Soft = XLColor.FromHtml("#D5EFFA");
    private static readonly XLColor Attention = XLColor.FromHtml("#BA1A1A");

    public static string FileName(int year, int month) =>
        $"Beyond-Movement-Report-{MonthlyReportLinks.MonthKey(year, month)}.xlsx";

    public static byte[] Build(MonthlyReport r)
    {
        using var book = new XLWorkbook();
        Summary(book.AddWorksheet("Summary"), r);
        Money(book.AddWorksheet("Money"), r);
        Sessions(book.AddWorksheet("Sessions"), r);
        AllSessions(book.AddWorksheet("All sessions"), r);
        Athletes(book.AddWorksheet("Athletes"), r);
        Observations(book.AddWorksheet("Observations"), r);

        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Summary(IXLWorksheet sheet, MonthlyReport r)
    {
        var title = MonthlyReportFormat.MonthTitle(r.Year, r.Month);
        sheet.Cell(1, 1).Value = $"Beyond Movement — Monthly Report — {title}";
        sheet.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16).Font.SetFontColor(Primary);
        var generated = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(r.GeneratedAtUtc, DateTimeKind.Utc), Dashboard.DashboardPeriods.Resolve(r.TimeZone));
        sheet.Cell(2, 1).Value = $"{r.CoachName} · {(r.MonthToDate ? "month so far, " : "")}generated {generated:d MMM yyyy, h:mm tt} ({r.TimeZone})";
        sheet.Cell(2, 1).Style.Font.SetFontColor(XLColor.Gray);

        var previous = MonthlyReportFormat.MonthName(r.Year, r.Month, -1);
        var row = Header(sheet, 4, "Headline numbers", ["", MonthlyReportFormat.MonthName(r.Year, r.Month), previous, "Change"]);
        var c = r.Current;
        var p = r.Previous;
        row = Kpi(sheet, row, "Income", c.IncomeMinor / 100m, p.IncomeMinor / 100m, money: true);
        row = Kpi(sheet, row, "Expenses", c.ExpensesMinor / 100m, p.ExpensesMinor / 100m, money: true);
        row = Kpi(sheet, row, "Net (income − expenses)", c.NetMinor / 100m, p.NetMinor / 100m, money: true);
        row = Kpi(sheet, row, "Sessions delivered", c.SessionsDelivered, p.SessionsDelivered);
        row = Kpi(sheet, row, "Hours coached", Math.Round(c.MinutesCoached / 60m, 1), Math.Round(p.MinutesCoached / 60m, 1));
        row = Kpi(sheet, row, "Athletes trained", c.AthletesTrained, p.AthletesTrained);
        row = Kpi(sheet, row, "Packages sold", c.PackagesSold, p.PackagesSold);
        row = Kpi(sheet, row, "New athletes", c.NewAthletes, p.NewAthletes);

        row++;
        row = Header(sheet, row, "Athletes on the roster", ["", "Count"]);
        row = Rows(sheet, row, [["Total", r.Roster.Total], ["Active", r.Roster.Active], ["Paused", r.Roster.Paused]]);

        row++;
        sheet.Cell(row, 1).Value = "Highlights";
        sheet.Cell(row, 1).Style.Font.SetBold().Font.SetFontSize(13).Font.SetFontColor(Primary);
        row++;
        foreach (var line in r.Highlights)
        {
            var cell = sheet.Cell(row++, 1);
            cell.Value = "• " + line;
            if (line.StartsWith("Needs attention", StringComparison.Ordinal))
                cell.Style.Font.SetFontColor(Attention);
        }

        Widths(sheet, 34, 16, 16, 12);
    }

    private static void Money(IXLWorksheet sheet, MonthlyReport r)
    {
        var row = Header(sheet, 1, "Income by package", ["Package", "Sold", "Amount"]);
        row = Rows(sheet, row, r.PackageSales.Select(x => new object[] { x.Package, x.Sold, x.AmountMinor / 100m }),
            moneyColumns: [3], total: ["Total", r.Current.PackagesSold, r.Current.IncomeMinor / 100m],
            empty: "No payments received this month.");

        row = Header(sheet, row + 1, "Payments received", ["Date", "Athlete", "Package", "Amount"]);
        row = Rows(sheet, row, r.Payments.Select(x => new object[] { x.PaidLocal, x.Athlete, x.Package, x.AmountMinor / 100m }),
            moneyColumns: [4], dateTimeColumns: [1], empty: "No payments received this month.");

        row = Header(sheet, row + 1, "Payments still waiting (as of today)", ["Since", "Athlete", "Package", "Amount"]);
        var zone = Dashboard.DashboardPeriods.Resolve(r.TimeZone);
        row = Rows(sheet, row, r.PendingPayments.Select(x => new object[]
            {
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(x.RequestedAtUtc, DateTimeKind.Utc), zone).Date,
                x.Athlete, x.Package, x.AmountMinor / 100m
            }),
            moneyColumns: [4], dateColumns: [1],
            total: r.PendingPayments.Count > 1 ? ["Total", "", "", r.PendingPayments.Sum(x => x.AmountMinor) / 100m] : null,
            empty: "Nothing waiting.");

        row = Header(sheet, row + 1, "Expenses", ["Date", "What", "", "Amount"]);
        Rows(sheet, row, r.Expenses.Select(x => new object[] { x.On.ToDateTime(TimeOnly.MinValue), x.Title, "", x.AmountMinor / 100m }),
            moneyColumns: [4], dateColumns: [1],
            total: ["Total", "", "", r.Current.ExpensesMinor / 100m], empty: "No expenses recorded this month.");

        Widths(sheet, 30, 28, 24, 16);
    }

    private static void Sessions(IXLWorksheet sheet, MonthlyReport r)
    {
        var s = r.Sessions;
        var ch = r.Changes;
        var row = Header(sheet, 1, "Delivered", ["Type", "Sessions", "Hours"]);
        row = Rows(sheet, row,
            [
                ["Face-to-face", s.FaceToFace, Math.Round(s.FaceToFaceMinutes / 60m, 1)],
                ["Online", s.Online, Math.Round(s.OnlineMinutes / 60m, 1)],
                ["Observations", s.Observations, Math.Round(s.ObservationMinutes / 60m, 1)]
            ],
            total: ["Total", s.Delivered, Math.Round(r.Current.MinutesCoached / 60m, 1)]);

        row = Header(sheet, row + 1, "Bookings and changes", ["", "Count"]);
        var lines = new List<object[]>
        {
            new object[] { "Sessions booked this month", ch.Bookings },
            new object[] { "No-shows", s.NoShows },
            new object[] { "Attendance rate (%)", s.AttendanceRatePercent is { } rate ? rate : "—" },
            new object[] { "Cancelled by athletes", ch.AthleteCancellations },
            new object[] { "…of which less than 24 hours before", ch.LateAthleteCancellations },
            new object[] { "Cancelled by you", ch.CoachCancellations },
            new object[] { "Rescheduled by athletes", ch.AthleteReschedules },
            new object[] { "Rescheduled by you", ch.CoachReschedules },
            new object[] { "Past sessions not marked yet", s.Unmarked },
        };
        if (r.MonthToDate) lines.Add(["Still to come this month", s.StillToCome]);
        row = Rows(sheet, row, lines);

        row = Header(sheet, row + 1, "Busiest days", ["Day", "Sessions"]);
        row = Rows(sheet, row, r.Weekdays.Select(x => new object[] { x.Label, x.Count }), empty: "No sessions delivered.");

        row = Header(sheet, row + 1, "Where sessions happened", ["Location", "Sessions"]);
        Rows(sheet, row, r.Locations.Select(x => new object[] { x.Label, x.Count }), empty: "No sessions delivered.");

        Widths(sheet, 38, 12, 12);
    }

    private static void AllSessions(IXLWorksheet sheet, MonthlyReport r)
    {
        string[] headers = ["Date and time", "Athlete", "Type", "Location", "Status", "Minutes"];
        for (var i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        StyleHeader(sheet.Range(1, 1, 1, headers.Length));

        var row = 2;
        foreach (var x in r.SessionList)
        {
            sheet.Cell(row, 1).Value = x.StartLocal;
            sheet.Cell(row, 1).Style.DateFormat.Format = DateTimeFormat;
            sheet.Cell(row, 2).Value = x.Athlete;
            sheet.Cell(row, 3).Value = x.Type;
            sheet.Cell(row, 4).Value = x.Location;
            sheet.Cell(row, 5).Value = x.Status;
            sheet.Cell(row, 6).Value = x.Minutes;
            row++;
        }

        if (r.SessionList.Count > 0) sheet.Range(1, 1, row - 1, headers.Length).SetAutoFilter();
        else sheet.Cell(2, 1).Value = "No sessions this month.";
        sheet.SheetView.FreezeRows(1);
        Widths(sheet, 28, 24, 14, 32, 16, 10);
    }

    private static void Athletes(IXLWorksheet sheet, MonthlyReport r)
    {
        var row = Header(sheet, 1, "Who trained", ["Athlete", "Sessions", "Hours", "No-shows", "Cancelled", "Sessions left"]);
        row = Rows(sheet, row, r.Athletes.Select(x => new object[]
            {
                x.Athlete, x.Attended, Math.Round(x.Minutes / 60m, 1), x.NoShows, x.Cancellations,
                x.SessionsLeft is { } left ? left : "No package"
            }),
            empty: "No sessions delivered this month.");

        row = Header(sheet, row + 1, "Due to renew", ["Athlete", "Package"]);
        row = Rows(sheet, row, r.Renewals.Select(x => new object[] { x.Athlete, x.Situation }),
            empty: "Nobody is about to run out of sessions.");

        row = Header(sheet, row + 1, "Haven't trained this month (nothing booked)", ["Athlete"]);
        row = Rows(sheet, row, r.Inactive.Select(x => new object[] { x }),
            empty: "Every active athlete trained or has a session booked.");

        row = Header(sheet, row + 1, "New athletes", ["Athlete"]);
        Rows(sheet, row, r.NewAthletes.Select(x => new object[] { x }), empty: "No new athletes this month.");

        Widths(sheet, 30, 34, 10, 10, 11, 14);
    }

    private static void Observations(IXLWorksheet sheet, MonthlyReport r)
    {
        var o = r.Observations;
        var row = Header(sheet, 1, "Observation requests made this month", ["", "Count"]);
        Rows(sheet, row, [["Requested", o.Requested], ["Confirmed", o.Confirmed], ["Declined", o.Declined], ["Waiting", o.Waiting]]);
        Widths(sheet, 36, 12);
    }

    // --- helpers ------------------------------------------------------------------------------

    /// <summary>A section title and a header row; returns the first row for data.</summary>
    private static int Header(IXLWorksheet sheet, int row, string title, string[] headers)
    {
        sheet.Cell(row, 1).Value = title;
        sheet.Cell(row, 1).Style.Font.SetBold().Font.SetFontSize(13).Font.SetFontColor(Primary);
        row++;
        for (var i = 0; i < headers.Length; i++) sheet.Cell(row, i + 1).Value = headers[i];
        StyleHeader(sheet.Range(row, 1, row, headers.Length));
        return row + 1;
    }

    private static void StyleHeader(IXLRange range) =>
        range.Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(Primary);

    private static int Kpi(IXLWorksheet sheet, int row, string label, decimal now, decimal before, bool money = false)
    {
        sheet.Cell(row, 1).Value = label;
        sheet.Cell(row, 2).Value = now;
        sheet.Cell(row, 3).Value = before;
        if (before != 0)
        {
            sheet.Cell(row, 4).Value = (now - before) / Math.Abs(before);
            sheet.Cell(row, 4).Style.NumberFormat.Format = "+0%;-0%;0%";
        }
        else
        {
            sheet.Cell(row, 4).Value = "—";
        }

        if (money)
            sheet.Range(row, 2, row, 3).Style.NumberFormat.Format = MoneyFormat;
        sheet.Range(row, 1, row, 4).Style.Fill.SetBackgroundColor(row % 2 == 0 ? Soft : XLColor.White);
        return row + 1;
    }

    /// <summary>Writes rows (and a bold total); returns the row after the last one written.</summary>
    private static int Rows(
        IXLWorksheet sheet, int row, IEnumerable<object[]> rows,
        int[]? moneyColumns = null, int[]? dateColumns = null, int[]? dateTimeColumns = null,
        object[]? total = null, string? empty = null)
    {
        var written = 0;
        foreach (var values in rows)
        {
            Write(sheet, row++, values, moneyColumns, dateColumns, dateTimeColumns);
            written++;
        }

        if (written == 0)
        {
            if (empty is not null)
            {
                sheet.Cell(row, 1).Value = empty;
                sheet.Cell(row, 1).Style.Font.SetItalic().Font.SetFontColor(XLColor.Gray);
                row++;
            }

            return row;
        }

        if (total is not null)
        {
            Write(sheet, row, total, moneyColumns, null, null);
            sheet.Range(row, 1, row, total.Length).Style.Font.SetBold()
                .Border.SetTopBorder(XLBorderStyleValues.Thin);
            row++;
        }

        return row;
    }

    private static void Write(
        IXLWorksheet sheet, int row, object[] values, int[]? moneyColumns, int[]? dateColumns, int[]? dateTimeColumns)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var cell = sheet.Cell(row, i + 1);
            cell.Value = values[i] switch
            {
                string s => s,
                int n => n,
                long n => n,
                decimal d => d,
                DateTime t => t,
                _ => values[i]?.ToString() ?? ""
            };

            var column = i + 1;
            if (moneyColumns?.Contains(column) == true && values[i] is decimal)
                cell.Style.NumberFormat.Format = MoneyFormat;
            if (dateColumns?.Contains(column) == true) cell.Style.DateFormat.Format = DateFormat;
            if (dateTimeColumns?.Contains(column) == true) cell.Style.DateFormat.Format = DateTimeFormat;
        }
    }

    /// <summary>Fixed widths: measuring text needs fonts the server's container does not have.</summary>
    private static void Widths(IXLWorksheet sheet, params double[] widths)
    {
        for (var i = 0; i < widths.Length; i++) sheet.Column(i + 1).Width = widths[i];
    }
}
