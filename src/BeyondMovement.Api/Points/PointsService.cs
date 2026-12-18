using BeyondMovement.Api.Dashboard;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Finance.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Points;

/// <summary>
/// The points rules, in one place. The app shows <see cref="Rules"/> as they are, so changing a
/// number here changes both what is paid and what athletes read.
/// </summary>
public static class PointsRules
{
    public const int TodayReply = 20;
    public const int SessionAttended = 50;

    /// <summary>Replies on at least this many days of a month earn <see cref="MonthlyReplies"/>.</summary>
    public const int MonthlyReplyTarget = 20;
    public const int MonthlyReplies = 50;

    /// <summary>Every this-many paid packages (the 3rd, 6th, 9th …) earns <see cref="PackagesBonus"/>.</summary>
    public const int PackagesEvery = 3;
    public const int PackagesBonus = 1500;

    /// <summary>What an athlete's <paramref name="count"/>th paid package earns on top, or 0.</summary>
    public static int PackagesBonusFor(int count) =>
        count > 0 && count % PackagesEvery == 0 ? PackagesBonus : 0;

    public static readonly IReadOnlyList<PointsRule> Rules =
    [
        new("TodayReply", "Reply to Beyond Movement Today", TodayReply,
            "Share your response to the day's Beyond Movement Today. Once a day, on the day itself."),
        new("SessionAttended", "Attend a session", SessionAttended,
            "Every session you attend with your coach."),
        new("MonthlyReplies", $"Reply on {MonthlyReplyTarget} days in a month", MonthlyReplies,
            $"Reply to Beyond Movement Today on at least {MonthlyReplyTarget} days of a month. Added at the end of the month."),
        new("PackagesBonus", $"Every {PackagesEvery} packages", PackagesBonus,
            $"Every {PackagesEvery}rd package you buy: your 3rd, 6th, 9th and so on."),
        new("CoachAward", "From your coach", 0,
            "Your coach can give you points for effort, progress and great moments.")
    ];
}

/// <param name="Points">0 when the coach decides the amount.</param>
public sealed record PointsRule(string Key, string Title, int Points, string Description);

/// <summary>One athlete's line in the launch backfill.</summary>
public sealed record BackfillRow(Guid AthleteUserId, string Name, int Sessions, int PaidPackages, int NewPoints);

/// <summary>An athlete's reply streak, for the coach.</summary>
/// <param name="CurrentStreak">Days in a row up to today, or up to yesterday when today has no reply yet.</param>
/// <param name="RepliesThisMonth">Days replied this calendar month (the coach's calendar).</param>
public sealed record ReplyStreak(int CurrentStreak, int RepliesThisMonth, DateOnly? LastReplyOn);

/// <summary>
/// Pays points. Every line goes through <see cref="AddAsync"/>, which never pays the same source
/// twice (a unique index backs it), so callers may retry freely.
/// </summary>
public sealed class PointsService(AppDbContext db, IClock clock, PointsAccess access)
{
    /// <summary>"Today" in the coach's calendar (Africa/Cairo for Nanno).</summary>
    public async Task<DateOnly> TodayAsync(Guid coachId, CancellationToken ct)
    {
        var zoneId = await db.Users.AsNoTracking().Where(x => x.Id == coachId).Select(x => x.TimeZone).SingleOrDefaultAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), DashboardPeriods.Resolve(zoneId)));
    }

    /// <summary>Adds a line unless one for this source already exists. Saves nothing: the caller does.</summary>
    /// <returns>The new line, or null when this source has already paid.</returns>
    public async Task<PointsEntry?> AddAsync(
        Guid coachId, Guid athleteUserId, int points, PointsReason reason, string sourceKey,
        CancellationToken ct, string? note = null, Guid? awardedBy = null, DateTime? atUtc = null)
    {
        if (points <= 0) return null;
        if (db.PointsEntries.Local.Any(x => x.AthleteUserId == athleteUserId && x.SourceKey == sourceKey)) return null;
        if (await db.PointsEntries.AnyAsync(x => x.AthleteUserId == athleteUserId && x.SourceKey == sourceKey, ct)) return null;

        var entry = PointsEntry.Earn(coachId, athleteUserId, points, reason, sourceKey, atUtc ?? clock.UtcNow, note, awardedBy);
        db.PointsEntries.Add(entry);
        return entry;
    }

    /// <summary>
    /// A session was just marked attended: 50 points. Called inside the attendance transaction,
    /// before it saves, so the points and the attendance commit together. Follow-up calls are the
    /// parent's, and imported sessions are history: neither earns anything.
    /// </summary>
    public async Task SessionAttendedAsync(Session session, CancellationToken ct)
    {
        if (session.DeliveryType == DeliveryType.FollowUpCall || session.Imported) return;

        var athleteUserId = await db.AthleteProfiles.AsNoTracking()
            .Where(x => x.Id == session.AthleteProfileId).Select(x => x.UserId).SingleAsync(ct);
        if (!await access.IsOnAsync(athleteUserId, ct)) return;

        await AddAsync(session.CoachId, athleteUserId, PointsRules.SessionAttended,
            PointsReason.SessionAttended, $"session:{session.Id}", ct);
    }

    /// <summary>
    /// A purchase was just paid and saved, inside its transaction: when it is the athlete's 3rd,
    /// 6th, 9th … paid package, adds the bonus and saves it. Only packages that cost money count
    /// (not sponsored or free ones); imported history has no purchase, so it never counts.
    /// </summary>
    /// <returns>The bonus line, when one was earned, so the athlete can be told after the commit.</returns>
    public async Task<PointsEntry?> PackagePaidAsync(PackagePurchase purchase, CancellationToken ct)
    {
        if (purchase.Status != PurchasePaymentStatus.Paid || purchase.PriceMinor <= 0) return null;
        if (!await access.IsOnAsync(purchase.AthleteUserId, ct)) return null;

        // One athlete's packages are counted one payment at a time, so two payments confirmed at
        // the same moment cannot both claim the same number.
        await db.Database.ExecuteSqlAsync(
            $"""select 1 from "Users" where "Id" = {purchase.AthleteUserId} for update""", ct);

        var count = await db.PackagePurchases.CountAsync(x => x.AthleteUserId == purchase.AthleteUserId
            && x.Status == PurchasePaymentStatus.Paid && x.PriceMinor > 0, ct);

        var bonus = await AddAsync(purchase.CoachId, purchase.AthleteUserId, PointsRules.PackagesBonusFor(count),
            PointsReason.PackagesBonus, $"packages:{count}", ct, note: $"Your {Ordinal(count)} package");
        if (bonus is not null) await db.SaveChangesAsync(ct);
        return bonus;
    }

    /// <summary>
    /// Pays what has happened in the app since launch as if points had existed then: 50 for every
    /// attended session (not imported history, not follow-up calls), and the bonus for every 3rd
    /// paid package, in the order they were paid. Each line is dated when it was earned. Safe to
    /// run again: sources already paid are skipped. Nothing is saved unless
    /// <paramref name="apply"/>; nobody is notified.
    /// </summary>
    public async Task<IReadOnlyList<BackfillRow>> BackfillAsync(bool apply, CancellationToken ct)
    {
        var sessions = await (
            from session in db.Sessions.AsNoTracking()
            join profile in db.AthleteProfiles.AsNoTracking() on session.AthleteProfileId equals profile.Id
            where session.Status == SessionStatus.Attended && !session.Imported
                  && session.DeliveryType != DeliveryType.FollowUpCall
            select new { session.Id, session.CoachId, AthleteUserId = profile.UserId, At = session.AttendedAtUtc ?? session.ScheduledEndUtc })
            .ToListAsync(ct);

        var purchases = await db.PackagePurchases.AsNoTracking()
            .Where(x => x.Status == PurchasePaymentStatus.Paid && x.PriceMinor > 0)
            .Select(x => new { x.Id, x.CoachId, x.AthleteUserId, At = x.PaidAtUtc ?? x.CreatedAtUtc })
            .ToListAsync(ct);

        var ids = sessions.Select(x => x.AthleteUserId).Concat(purchases.Select(x => x.AthleteUserId)).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.FullName ?? x.Email, ct);

        var result = new List<BackfillRow>();
        foreach (var athleteUserId in ids)
        {
            var added = 0;
            var mine = sessions.Where(x => x.AthleteUserId == athleteUserId).ToList();
            foreach (var s in mine)
                if (await AddAsync(s.CoachId, athleteUserId, PointsRules.SessionAttended, PointsReason.SessionAttended,
                        $"session:{s.Id}", ct, atUtc: s.At) is not null)
                    added += PointsRules.SessionAttended;

            var paid = purchases.Where(x => x.AthleteUserId == athleteUserId).OrderBy(x => x.At).ThenBy(x => x.Id).ToList();
            for (var i = 0; i < paid.Count; i++)
            {
                var number = i + 1;
                if (await AddAsync(paid[i].CoachId, athleteUserId, PointsRules.PackagesBonusFor(number), PointsReason.PackagesBonus,
                        $"packages:{number}", ct, note: $"Your {Ordinal(number)} package", atUtc: paid[i].At) is { } bonus)
                    added += bonus.Points;
            }

            result.Add(new BackfillRow(athleteUserId, names.GetValueOrDefault(athleteUserId, "(unknown)"), mine.Count, paid.Count, added));
        }

        if (apply) await db.SaveChangesAsync(ct);
        else db.ChangeTracker.Clear();
        return result;
    }

    public Task<int> BalanceAsync(Guid athleteUserId, CancellationToken ct) =>
        db.PointsEntries.Where(x => x.AthleteUserId == athleteUserId).SumAsync(x => x.Points, ct);

    /// <summary>Reply streaks for several athletes at once, as of the coach's today.</summary>
    public async Task<IReadOnlyDictionary<Guid, ReplyStreak>> StreaksAsync(
        Guid coachId, IReadOnlyCollection<Guid> athleteUserIds, CancellationToken ct)
    {
        var today = await TodayAsync(coachId, ct);
        var ids = athleteUserIds.Distinct().ToList();

        // A streak can't be longer than the days since the first reply; a year back is plenty.
        var since = today.AddDays(-366);
        var dates = await db.TodayReplies.AsNoTracking()
            .Where(x => ids.Contains(x.AthleteUserId) && x.Date >= since)
            .Select(x => new { x.AthleteUserId, x.Date })
            .ToListAsync(ct);

        var byAthlete = dates.GroupBy(x => x.AthleteUserId).ToDictionary(g => g.Key, g => g.Select(x => x.Date).ToHashSet());

        return ids.ToDictionary(id => id, id =>
        {
            if (!byAthlete.TryGetValue(id, out var days)) return new ReplyStreak(0, 0, null);
            return Streak(days, today);
        });
    }

    public static ReplyStreak Streak(IReadOnlySet<DateOnly> days, DateOnly today)
    {
        var day = days.Contains(today) ? today : today.AddDays(-1);
        var streak = 0;
        while (days.Contains(day))
        {
            streak++;
            day = day.AddDays(-1);
        }

        var thisMonth = days.Count(x => x.Year == today.Year && x.Month == today.Month);
        return new ReplyStreak(streak, thisMonth, days.Count == 0 ? null : days.Max());
    }

    public static string Ordinal(int n) =>
        (n % 100) is 11 or 12 or 13 ? $"{n}th"
        : (n % 10) switch { 1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th" };
}

/// <summary>Tells athletes about points they did not earn by tapping something themselves.</summary>
public sealed class PointsNotifications(NotificationPublisher publisher)
{
    public Task EarnedAsync(IEnumerable<PointsEntry> entries, CancellationToken ct) =>
        publisher.PublishAsync(entries.Select(x => new NotificationDraft(
            x.AthleteUserId, NotificationType.PointsEarned,
            $"You earned {x.Points:N0} points",
            x.Reason switch
            {
                PointsReason.CoachAward => x.Note ?? "From your coach.",
                PointsReason.PackagesBonus => $"{x.Note}: thank you!",
                PointsReason.MonthlyReplies => $"For replying to Beyond Movement Today on {PointsRules.MonthlyReplyTarget} days or more last month.",
                _ => "Keep going!"
            },
            NotificationLinks.AthletePoints, x.Id, $"points:{x.Id}")), ct);
}

/// <summary>
/// Every morning at 9:00 Cairo time, every active athlete is called to reply to the day's
/// "Beyond Movement Today". Once a day at most (the dedup key is the date).
/// </summary>
public sealed class DailyTodayNotificationJob(AppDbContext db, NotificationPublisher publisher, IClock clock, PointsAccess access)
{
    public const string RecurringJobId = "notifications:beyond-movement-today";
    public const string Cron = "0 9 * * *";
    public const string ScheduleTimeZone = "Africa/Cairo";

    public const string Title = "Good Morning, this is your calling from Beyond Movement Today";
    public const string Body = "Come share your response and earn your points.";

    [Hangfire.AutomaticRetry(Attempts = 0)]
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), DashboardPeriods.Resolve(ScheduleTimeZone)));

        var athletes = await access.OnlyOn(db.Users.AsNoTracking())
            .Where(x => x.Role == UserRole.Athlete && x.Status == UserStatus.Active)
            .Select(x => x.Id)
            .ToListAsync(ct);

        var date = today.ToString("yyyy-MM-dd");
        await publisher.PublishAsync(athletes.Select(userId => new NotificationDraft(
            userId, NotificationType.BeyondMovementToday, Title, Body,
            NotificationLinks.AthleteToday, null, $"today:{date}")), ct);

        return athletes.Count;
    }
}

/// <summary>
/// Just after midnight on the 1st (Cairo time): athletes who replied to "Beyond Movement Today"
/// on at least 20 days of the month that ended earn 50 points. Safe to run again: the month is the
/// source key.
/// </summary>
public sealed class MonthlyRepliesBonusJob(
    AppDbContext db, PointsService points, PointsNotifications notifications, IClock clock, PointsAccess access)
{
    public const string RecurringJobId = "points:monthly-replies";
    public const string Cron = "15 0 1 * *";
    public const string ScheduleTimeZone = "Africa/Cairo";

    [Hangfire.AutomaticRetry(Attempts = 3)]
    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), DashboardPeriods.Resolve(ScheduleTimeZone)));
        return await PayAsync(new DateOnly(today.Year, today.Month, 1).AddMonths(-1), ct);
    }

    /// <summary>Pays the bonus for the month starting <paramref name="month"/>.</summary>
    public async Task<int> PayAsync(DateOnly month, CancellationToken ct)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        var next = first.AddMonths(1);

        var qualifying = await db.TodayReplies.AsNoTracking()
            .Where(x => x.Date >= first && x.Date < next)
            .GroupBy(x => new { x.CoachId, x.AthleteUserId })
            .Where(g => g.Count() >= PointsRules.MonthlyReplyTarget)
            .Select(g => g.Key)
            .ToListAsync(ct);

        var paid = new List<PointsEntry>();
        foreach (var athlete in qualifying)
        {
            if (!await access.IsOnAsync(athlete.AthleteUserId, ct)) continue;
            if (await points.AddAsync(athlete.CoachId, athlete.AthleteUserId, PointsRules.MonthlyReplies,
                    PointsReason.MonthlyReplies, $"monthly:{first:yyyy-MM}", ct,
                    note: $"Replied on {PointsRules.MonthlyReplyTarget}+ days in {first:MMMM yyyy}") is { } entry)
                paid.Add(entry);
        }

        await db.SaveChangesAsync(ct);
        await notifications.EarnedAsync(paid, ct);
        return paid.Count;
    }
}
