namespace BeyondMovement.Api.Reports;

/// <summary>
/// Everything the coach's monthly report shows: one month, in the coach's own time zone, set
/// against the month before it. Money is in piastres, as everywhere else in the API.
/// </summary>
public sealed record MonthlyReport(
    string CoachName,
    int Year,
    int Month,
    string TimeZone,
    bool MonthToDate,
    DateTime GeneratedAtUtc,
    ReportKpis Current,
    ReportKpis Previous,
    RosterCounts Roster,
    IReadOnlyList<string> Highlights,
    IReadOnlyList<PackageSalesLine> PackageSales,
    IReadOnlyList<PendingPaymentLine> PendingPayments,
    IReadOnlyList<ExpenseLine> Expenses,
    SessionBreakdown Sessions,
    ChangeBreakdown Changes,
    IReadOnlyList<CountLine> Weekdays,
    IReadOnlyList<CountLine> Locations,
    IReadOnlyList<AthleteActivityLine> Athletes,
    IReadOnlyList<string> NewAthletes,
    IReadOnlyList<RenewalLine> Renewals,
    IReadOnlyList<string> Inactive,
    ObservationBreakdown Observations,
    IReadOnlyList<SessionLine> SessionList,
    IReadOnlyList<PaymentLine> Payments);

/// <summary>The headline numbers, read the same way for both months so they compare.</summary>
public sealed record ReportKpis(
    long IncomeMinor,
    long ExpensesMinor,
    int SessionsDelivered,
    int MinutesCoached,
    int AthletesTrained,
    int NewAthletes,
    int PackagesSold)
{
    public long NetMinor => IncomeMinor - ExpensesMinor;
}

public sealed record RosterCounts(int Total, int Active, int Paused);

public sealed record PackageSalesLine(string Package, int Sold, long AmountMinor);

public sealed record PendingPaymentLine(string Athlete, string Package, long AmountMinor, DateTime RequestedAtUtc);

public sealed record ExpenseLine(DateOnly On, string Title, long AmountMinor);

public sealed record SessionBreakdown(
    int Online,
    int FaceToFace,
    int Observations,
    int OnlineMinutes,
    int FaceToFaceMinutes,
    int ObservationMinutes,
    int NoShows,
    int Unmarked,
    int StillToCome)
{
    public int Delivered => Online + FaceToFace + Observations;

    /// <summary>Attended out of attended plus no-shows; null when neither happened.</summary>
    public int? AttendanceRatePercent =>
        Delivered + NoShows == 0 ? null : (int)Math.Round(100.0 * Delivered / (Delivered + NoShows));
}

public sealed record ChangeBreakdown(
    int Bookings,
    int AthleteCancellations,
    int LateAthleteCancellations,
    int CoachCancellations,
    int AthleteReschedules,
    int CoachReschedules);

public sealed record CountLine(string Label, int Count);

public sealed record AthleteActivityLine(
    string Athlete, int Attended, int Minutes, int NoShows, int Cancellations, int? SessionsLeft);

public sealed record RenewalLine(string Athlete, string Situation);

/// <summary>One session of the month, for the spreadsheet's full list. Times are the coach's local.</summary>
public sealed record SessionLine(
    DateTime StartLocal, string Athlete, string Type, string Location, string Status, int Minutes);

/// <summary>One payment received in the month. Time is the coach's local.</summary>
public sealed record PaymentLine(DateTime PaidLocal, string Athlete, string Package, long AmountMinor);

public sealed record ObservationBreakdown(int Requested, int Confirmed, int Declined, int Waiting);
