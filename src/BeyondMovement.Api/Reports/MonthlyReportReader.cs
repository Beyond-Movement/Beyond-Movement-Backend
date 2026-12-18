using System.Globalization;
using BeyondMovement.Api.Dashboard;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Finance.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// Builds the coach's monthly report. Read-only, and it reads rows rather than aggregating in
/// SQL: one coach's month is a few hundred rows at most, and computing in memory keeps every
/// number in the report derived from the same rows.
/// <para>
/// The month is the coach's own calendar month (their <c>User.TimeZone</c>), the same boundaries
/// the dashboard and the finance summary use. Sessions belong to the month they were scheduled
/// in; money to the month it was paid in; expenses to the date on the receipt; bookings,
/// cancellations and reschedules to the month they were made in.
/// </para>
/// </summary>
public sealed class MonthlyReportReader(AppDbContext db, IClock clock, ReportExclusions exclusions)
{
    /// <summary>An active package with this many sessions left, or fewer, is due for renewal.</summary>
    public const int RenewalThreshold = 1;

    public async Task<TimeZoneInfo> ZoneOfAsync(Guid coachId, CancellationToken ct) =>
        DashboardPeriods.Resolve(await db.Users.AsNoTracking()
            .Where(x => x.Id == coachId)
            .Select(x => x.TimeZone)
            .SingleOrDefaultAsync(ct));

    /// <summary>The coach's current calendar month.</summary>
    public async Task<(int Year, int Month)> CurrentMonthAsync(Guid coachId, CancellationToken ct)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), await ZoneOfAsync(coachId, ct));
        return (local.Year, local.Month);
    }

    public async Task<MonthlyReport> ReadAsync(Guid coachId, int year, int month, CancellationToken ct)
    {
        var nowUtc = clock.UtcNow;
        var zone = await ZoneOfAsync(coachId, ct);
        var window = DashboardPeriods.Month(year, month, zone);
        var fromUtc = window.FromUtc!.Value;
        var toUtc = window.ToUtc!.Value;
        var previousStart = new DateTime(year, month, 1).AddMonths(-1);
        var previous = DashboardPeriods.Month(previousStart.Year, previousStart.Month, zone);

        var coachName = await db.Users.AsNoTracking()
            .Where(x => x.Id == coachId)
            .Select(x => x.FullName ?? x.Email)
            .SingleOrDefaultAsync(ct) ?? "Coach";

        var athletes = await (
                from profile in exclusions.Profiles(db.AthleteProfiles.AsNoTracking())
                join user in db.Users.AsNoTracking() on profile.UserId equals user.Id
                where profile.CoachId == coachId && profile.DeletedAtUtc == null
                      && user.Status != UserStatus.Deleted
                select new Athlete(profile.Id, user.FullName ?? user.Email, user.Status, profile.CreatedAtUtc))
            .ToListAsync(ct);
        var names = athletes.ToDictionary(x => x.ProfileId, x => x.Name);
        string NameOf(Guid profileId) => names.GetValueOrDefault(profileId, "Former athlete");

        // Imported history (before the app) and test accounts are left out of the coach's report.
        var sessions = await exclusions.Sessions(db.Sessions.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.ScheduledStartUtc >= fromUtc && x.ScheduledStartUtc < toUtc && !x.Imported)
            .Select(x => new SessionRow(
                x.AthleteProfileId, x.ScheduledStartUtc, x.DurationMinutes, x.DeliveryType, x.Status,
                x.LocationOrPlatform))
            .ToListAsync(ct);

        var changes = await (
                from change in db.SchedulingChanges.AsNoTracking()
                join session in exclusions.Sessions(db.Sessions.AsNoTracking()) on change.SessionId equals session.Id
                where session.CoachId == coachId && change.OccurredAtUtc >= fromUtc && change.OccurredAtUtc < toUtc
                select new ChangeRow(session.AthleteProfileId, change.Type, change.ChangedBy, change.Late))
            .ToListAsync(ct);

        var paid = await exclusions.Purchases(db.PackagePurchases.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Status == PurchasePaymentStatus.Paid
                        && x.PaidAtUtc >= fromUtc && x.PaidAtUtc < toUtc)
            .OrderBy(x => x.PaidAtUtc)
            .Select(x => new { x.AthleteProfileId, x.PackageName, x.PriceMinor, PaidAtUtc = x.PaidAtUtc!.Value })
            .ToListAsync(ct);

        var pending = await exclusions.Purchases(db.PackagePurchases.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Status == PurchasePaymentStatus.Pending)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => new { x.AthleteProfileId, x.PackageName, x.PriceMinor, x.CreatedAtUtc })
            .ToListAsync(ct);

        var (firstDay, lastDay) = LocalDays(window, zone);
        var expenses = await db.Expenses.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.IncurredOn >= firstDay && x.IncurredOn <= lastDay)
            .OrderBy(x => x.IncurredOn).ThenBy(x => x.Id)
            .Select(x => new ExpenseLine(x.IncurredOn, x.Title, x.AmountMinor))
            .ToListAsync(ct);

        var activePackages = await exclusions.Packages(db.PurchasedPackages.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Status == PurchasedPackageStatus.Active)
            .Select(x => new { x.AthleteProfileId, x.Name, Left = x.TotalSessions - x.UsedSessions })
            .ToListAsync(ct);

        var everHadPackage = (await exclusions.Packages(db.PurchasedPackages.AsNoTracking())
                .Where(x => x.CoachId == coachId)
                .Select(x => x.AthleteProfileId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var bookedAhead = (await exclusions.Sessions(db.Sessions.AsNoTracking())
                .Where(x => x.CoachId == coachId && x.Status == SessionStatus.Scheduled && x.ScheduledStartUtc >= nowUtc)
                .Select(x => x.AthleteProfileId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();

        var observations = await exclusions.Observations(db.ObservationRequests.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtc)
            .Select(x => x.Status)
            .ToListAsync(ct);

        // --- sessions ---------------------------------------------------------------------
        var attended = sessions.Where(x => x.Status == SessionStatus.Attended).ToList();
        int Count(DeliveryType type) => attended.Count(x => x.DeliveryType == type);
        int Minutes(DeliveryType type) => attended.Where(x => x.DeliveryType == type).Sum(x => x.DurationMinutes);

        var sessionBreakdown = new SessionBreakdown(
            Count(DeliveryType.Online), Count(DeliveryType.FaceToFace), Count(DeliveryType.Observation),
            Minutes(DeliveryType.Online), Minutes(DeliveryType.FaceToFace), Minutes(DeliveryType.Observation),
            NoShows: sessions.Count(x => x.Status == SessionStatus.NoShow),
            Unmarked: sessions.Count(x => x.Status == SessionStatus.Scheduled && x.StartUtc < nowUtc),
            StillToCome: sessions.Count(x => x.Status == SessionStatus.Scheduled && x.StartUtc >= nowUtc));

        var changeBreakdown = new ChangeBreakdown(
            Bookings: changes.Count(x => x.Type == SchedulingChangeType.Booked),
            AthleteCancellations: changes.Count(x => x.Type == SchedulingChangeType.Cancelled && x.By == SchedulingActor.Athlete),
            LateAthleteCancellations: changes.Count(x => x.Type == SchedulingChangeType.Cancelled && x.By == SchedulingActor.Athlete && x.Late),
            CoachCancellations: changes.Count(x => x.Type == SchedulingChangeType.Cancelled && x.By == SchedulingActor.Coach),
            AthleteReschedules: changes.Count(x => x.Type == SchedulingChangeType.Rescheduled && x.By == SchedulingActor.Athlete),
            CoachReschedules: changes.Count(x => x.Type == SchedulingChangeType.Rescheduled && x.By == SchedulingActor.Coach));

        var weekdays = attended
            .GroupBy(x => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(x.StartUtc, DateTimeKind.Utc), zone).DayOfWeek)
            .Select(g => new CountLine(CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(g.Key), g.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Label)
            .ToList();

        var locations = attended
            .GroupBy(x => x.DeliveryType == DeliveryType.Online
                ? "Online"
                : string.IsNullOrWhiteSpace(x.Location) ? "Location not set" : x.Location.Trim())
            .Select(g => new CountLine(g.Key, g.Count()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Label)
            .ToList();

        // --- athletes ---------------------------------------------------------------------
        var leftByAthlete = activePackages
            .GroupBy(x => x.AthleteProfileId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Left));

        var activity = sessions
            .Where(x => x.Status is SessionStatus.Attended or SessionStatus.NoShow)
            .Select(x => x.AthleteProfileId)
            .Concat(changes.Where(x => x.Type == SchedulingChangeType.Cancelled && x.By == SchedulingActor.Athlete)
                .Select(x => x.AthleteProfileId))
            .Distinct()
            .Select(id => new AthleteActivityLine(
                NameOf(id),
                attended.Count(x => x.AthleteProfileId == id),
                attended.Where(x => x.AthleteProfileId == id).Sum(x => x.DurationMinutes),
                sessions.Count(x => x.AthleteProfileId == id && x.Status == SessionStatus.NoShow),
                changes.Count(x => x.AthleteProfileId == id && x.Type == SchedulingChangeType.Cancelled
                                   && x.By == SchedulingActor.Athlete),
                leftByAthlete.TryGetValue(id, out var left) ? left : null))
            .OrderByDescending(x => x.Attended).ThenBy(x => x.Athlete)
            .ToList();

        var newAthletes = athletes
            .Where(x => x.JoinedUtc >= fromUtc && x.JoinedUtc < toUtc)
            .OrderBy(x => x.JoinedUtc)
            .Select(x => x.Name)
            .ToList();

        var activeAthletes = athletes.Where(x => x.Status == UserStatus.Active).ToList();

        var renewals = new List<RenewalLine>();
        foreach (var athlete in activeAthletes.OrderBy(x => x.Name))
        {
            var packages = activePackages.Where(x => x.AthleteProfileId == athlete.ProfileId).ToList();
            if (packages.Count > 0)
            {
                var left = packages.Sum(x => x.Left);
                if (left <= RenewalThreshold)
                    renewals.Add(new RenewalLine(athlete.Name, left == 0
                        ? $"{packages[0].Name}: no sessions left"
                        : $"{packages[0].Name}: 1 session left"));
            }
            else if (everHadPackage.Contains(athlete.ProfileId))
            {
                renewals.Add(new RenewalLine(athlete.Name, "Package finished, no new one yet"));
            }
        }

        var trainedThisMonth = sessions
            .Where(x => x.Status is SessionStatus.Attended or SessionStatus.Scheduled)
            .Select(x => x.AthleteProfileId)
            .ToHashSet();
        var inactive = activeAthletes
            .Where(x => !trainedThisMonth.Contains(x.ProfileId) && !bookedAhead.Contains(x.ProfileId))
            .Select(x => x.Name)
            .OrderBy(x => x)
            .ToList();

        // --- money ------------------------------------------------------------------------
        var packageSales = paid
            .GroupBy(x => x.PackageName)
            .Select(g => new PackageSalesLine(g.Key, g.Count(), g.Sum(x => x.PriceMinor)))
            .OrderByDescending(x => x.AmountMinor).ThenBy(x => x.Package)
            .ToList();

        var pendingLines = pending
            .Select(x => new PendingPaymentLine(NameOf(x.AthleteProfileId), x.PackageName, x.PriceMinor, x.CreatedAtUtc))
            .ToList();

        var current = new ReportKpis(
            paid.Sum(x => x.PriceMinor),
            expenses.Sum(x => x.AmountMinor),
            attended.Count,
            attended.Sum(x => x.DurationMinutes),
            attended.Select(x => x.AthleteProfileId).Distinct().Count(),
            newAthletes.Count,
            paid.Count);

        var previousKpis = await KpisAsync(coachId, previous, zone, ct);

        var observationBreakdown = new ObservationBreakdown(
            observations.Count,
            observations.Count(x => x == ObservationRequestStatus.Accepted),
            observations.Count(x => x == ObservationRequestStatus.Declined),
            observations.Count(x => x == ObservationRequestStatus.Pending));

        DateTime Local(DateTime utc) =>
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

        var sessionList = sessions
            .OrderBy(x => x.StartUtc)
            .Select(x => new SessionLine(
                Local(x.StartUtc),
                NameOf(x.AthleteProfileId),
                x.DeliveryType switch
                {
                    DeliveryType.FaceToFace => "Face-to-face",
                    DeliveryType.Online => "Online",
                    DeliveryType.FollowUpCall => "Parent follow-up call",
                    _ => "Observation"
                },
                x.DeliveryType is DeliveryType.Online or DeliveryType.FollowUpCall ? "Online" : x.Location?.Trim() ?? "",
                x.Status switch
                {
                    SessionStatus.Attended => "Attended",
                    SessionStatus.NoShow => "No-show",
                    SessionStatus.Cancelled => "Cancelled",
                    _ when x.StartUtc < nowUtc => "Not marked yet",
                    _ => "Upcoming"
                },
                x.DurationMinutes))
            .ToList();

        var payments = paid
            .Select(x => new PaymentLine(Local(x.PaidAtUtc), NameOf(x.AthleteProfileId), x.PackageName, x.PriceMinor))
            .ToList();

        var monthToDate = nowUtc < toUtc;
        var report = new MonthlyReport(
            coachName, year, month, zone.Id, monthToDate, nowUtc,
            current, previousKpis,
            new RosterCounts(athletes.Count, activeAthletes.Count, athletes.Count(x => x.Status == UserStatus.Paused)),
            [],
            packageSales, pendingLines, expenses, sessionBreakdown, changeBreakdown,
            weekdays, locations, activity, newAthletes, renewals, inactive, observationBreakdown,
            sessionList, payments);

        return report with { Highlights = MonthlyReportHighlights.For(report) };
    }

    /// <summary>The headline numbers alone, for the month the report compares against.</summary>
    private async Task<ReportKpis> KpisAsync(
        Guid coachId, DashboardWindow window, TimeZoneInfo zone, CancellationToken ct)
    {
        var fromUtc = window.FromUtc!.Value;
        var toUtc = window.ToUtc!.Value;

        var attended = await exclusions.Sessions(db.Sessions.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Status == SessionStatus.Attended && !x.Imported
                        && x.ScheduledStartUtc >= fromUtc && x.ScheduledStartUtc < toUtc)
            .Select(x => new { x.AthleteProfileId, x.DurationMinutes })
            .ToListAsync(ct);

        var paid = await exclusions.Purchases(db.PackagePurchases.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Status == PurchasePaymentStatus.Paid
                        && x.PaidAtUtc >= fromUtc && x.PaidAtUtc < toUtc)
            .Select(x => x.PriceMinor)
            .ToListAsync(ct);

        var (firstDay, lastDay) = LocalDays(window, zone);
        var expenses = await db.Expenses.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.IncurredOn >= firstDay && x.IncurredOn <= lastDay)
            .SumAsync(x => x.AmountMinor, ct);

        var newAthletes = await exclusions.Profiles(db.AthleteProfiles.AsNoTracking())
            .CountAsync(x => x.CoachId == coachId && x.DeletedAtUtc == null
                             && x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtc, ct);

        return new ReportKpis(
            paid.Sum(), expenses, attended.Count, attended.Sum(x => x.DurationMinutes),
            attended.Select(x => x.AthleteProfileId).Distinct().Count(), newAthletes, paid.Count);
    }

    /// <summary>The first and last local date of a month window, for date-only columns.</summary>
    private static (DateOnly First, DateOnly Last) LocalDays(DashboardWindow window, TimeZoneInfo zone)
    {
        DateOnly LocalDate(DateTime utc) => DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));
        return (LocalDate(window.FromUtc!.Value), LocalDate(window.ToUtc!.Value).AddDays(-1));
    }

    private sealed record Athlete(Guid ProfileId, string Name, UserStatus Status, DateTime JoinedUtc);

    private sealed record SessionRow(
        Guid AthleteProfileId, DateTime StartUtc, int DurationMinutes, DeliveryType DeliveryType,
        SessionStatus Status, string? Location);

    private sealed record ChangeRow(Guid AthleteProfileId, SchedulingChangeType Type, SchedulingActor By, bool Late);
}
