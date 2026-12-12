using System.Globalization;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// The report's opening lines: what changed, and what needs the coach's attention, in plain
/// sentences. Only lines with something to say are included.
/// </summary>
public static class MonthlyReportHighlights
{
    public static IReadOnlyList<string> For(MonthlyReport r)
    {
        var lines = new List<string>();
        var previous = MonthlyReportFormat.MonthName(r.Year, r.Month, -1);
        var now = r.Current;
        var before = r.Previous;

        if (r.MonthToDate && r.Sessions.StillToCome > 0)
            lines.Add($"This is the month so far: {Plural(r.Sessions.StillToCome, "more session is", "more sessions are")} booked before it ends.");

        lines.Add($"Income was {MonthlyReportFormat.Money(now.IncomeMinor)}{Change(now.IncomeMinor, before.IncomeMinor, previous)}.");

        if (now.ExpensesMinor > 0 || now.IncomeMinor > 0)
            lines.Add(now.NetMinor >= 0
                ? $"After {MonthlyReportFormat.Money(now.ExpensesMinor)} of expenses, you kept {MonthlyReportFormat.Money(now.NetMinor)}."
                : $"Expenses ({MonthlyReportFormat.Money(now.ExpensesMinor)}) were {MonthlyReportFormat.Money(-now.NetMinor)} more than income.");

        lines.Add($"You delivered {Plural(now.SessionsDelivered, "session", "sessions")} " +
                  $"({MonthlyReportFormat.Hours(now.MinutesCoached)}) to {Plural(now.AthletesTrained, "athlete", "athletes")}" +
                  $"{Change(now.SessionsDelivered, before.SessionsDelivered, previous)}.");

        if (r.Sessions.AttendanceRatePercent is { } rate && r.Sessions.NoShows > 0)
            lines.Add($"Attendance was {rate}%: {Plural(r.Sessions.NoShows, "no-show", "no-shows")}.");

        if (r.Weekdays.Count > 0 && r.Weekdays[0].Count > 1)
            lines.Add($"Your busiest day was {r.Weekdays[0].Label} ({Plural(r.Weekdays[0].Count, "session", "sessions")}).");

        if (r.NewAthletes.Count > 0)
            lines.Add($"{Plural(r.NewAthletes.Count, "new athlete", "new athletes")} joined: {string.Join(", ", r.NewAthletes)}.");

        if (now.PackagesSold > 0)
            lines.Add($"{Plural(now.PackagesSold, "package was", "packages were")} paid for.");

        if (r.Changes.LateAthleteCancellations > 0)
            lines.Add($"{Plural(r.Changes.LateAthleteCancellations, "cancellation was", "cancellations were")} made by athletes less than 24 hours before the session.");

        if (r.Sessions.Unmarked > 0)
            lines.Add($"Needs attention: {Plural(r.Sessions.Unmarked, "past session is", "past sessions are")} not marked as attended or no-show yet.");

        if (r.PendingPayments.Count > 0)
            lines.Add($"Needs attention: {Plural(r.PendingPayments.Count, "payment is", "payments are")} still waiting " +
                      $"({MonthlyReportFormat.Money(r.PendingPayments.Sum(x => x.AmountMinor))}).");

        if (r.Renewals.Count > 0)
            lines.Add($"Opportunity: {Plural(r.Renewals.Count, "athlete is", "athletes are")} due to renew a package.");

        if (r.Inactive.Count > 0)
            lines.Add($"Opportunity: {Plural(r.Inactive.Count, "athlete hasn't", "athletes haven't")} trained this month and {(r.Inactive.Count == 1 ? "has" : "have")} nothing booked.");

        return lines;
    }

    private static string Change(long now, long before, string previousMonth)
    {
        if (before == 0) return now == 0 ? "" : $" (none in {previousMonth})";
        var percent = (int)Math.Round(100.0 * (now - before) / before);
        return percent switch
        {
            0 => $", the same as {previousMonth}",
            > 0 => $", up {percent}% on {previousMonth}",
            _ => $", down {-percent}% on {previousMonth}"
        };
    }

    private static string Plural(int count, string one, string many) =>
        $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";
}
