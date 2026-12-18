using BeyondMovement.Api.Dashboard;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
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

    /// <summary>Every this-many attended sessions (12, 24, 36 …) earns <see cref="FirstMilestone"/>.</summary>
    public const int FirstMilestoneEvery = 12;
    public const int FirstMilestone = 1250;

    /// <summary>Every this-many attended sessions (20, 40, 60 …) earns <see cref="SecondMilestone"/>.</summary>
    public const int SecondMilestoneEvery = 20;
    public const int SecondMilestone = 2500;

    /// <summary>
    /// The milestones reached at an athlete's <paramref name="count"/>th attended session. The two
    /// repeat independently, so a session can reach both (the 60th): each has its own source key.
    /// </summary>
    public static IReadOnlyList<(int Points, string SourceKey)> MilestonesFor(int count)
    {
        var reached = new List<(int, string)>(2);
        if (count <= 0) return reached;
        if (count % FirstMilestoneEvery == 0) reached.Add((FirstMilestone, $"milestone:{count}:{FirstMilestoneEvery}"));
        if (count % SecondMilestoneEvery == 0) reached.Add((SecondMilestone, $"milestone:{count}:{SecondMilestoneEvery}"));
        return reached;
    }

    public static readonly IReadOnlyList<PointsRule> Rules =
    [
        new("TodayReply", "Reply to Beyond Movement Today", TodayReply,
            "Share your response to the day's Beyond Movement Today. Once a day, on the day itself."),
        new("SessionAttended", "Attend a session", SessionAttended,
            "Every session you attend with your coach."),
        new("MonthlyReplies", $"Reply on {MonthlyReplyTarget} days in a month", MonthlyReplies,
            $"Reply to Beyond Movement Today on at least {MonthlyReplyTarget} days of a month. Added at the end of the month."),
        new("FirstMilestone", "12 sessions", FirstMilestone,
            "Your 12th session, and again at the 24th, 36th and every 12 sessions after."),
        new("SecondMilestone", "20 sessions", SecondMilestone,
            "Your 20th session, and again at the 40th, 60th and every 20 sessions after."),
        new("CoachAward", "From your coach", 0,
            "Your coach can give you points for effort, progress and great moments.")
    ];
}

/// <param name="Points">0 when the coach decides the amount.</param>
public sealed record PointsRule(string Key, string Title, int Points, string Description);

/// <summary>An athlete's reply streak, for the coach.</summary>
/// <param name="CurrentStreak">Days in a row up to today, or up to yesterday when today has no reply yet.</param>
/// <param name="RepliesThisMonth">Days replied this calendar month (the coach's calendar).</param>
public sealed record ReplyStreak(int CurrentStreak, int RepliesThisMonth, DateOnly? LastReplyOn);

/// <summary>
/// Pays points. Every line goes through <see cref="AddAsync"/>, which never pays the same source
/// twice (a unique index backs it), so callers may retry freely.
/// </summary>
public sealed class PointsService(AppDbContext db, IClock clock)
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
    /// A session was just marked attended: 50 points, and any milestone it reaches (every 12th and
    /// every 20th session). Called inside the attendance transaction, before it saves, so the points and the
    /// attendance commit together. Only sessions attended since points began count (the count is
    /// of the athlete's own session lines). Follow-up calls are the parent's, and earn nothing.
    /// </summary>
    /// <returns>The milestone lines reached (none, one or two), so the athlete can be told.</returns>
    public async Task<IReadOnlyList<PointsEntry>> SessionAttendedAsync(Session session, CancellationToken ct)
    {
        if (session.DeliveryType == DeliveryType.FollowUpCall || session.Imported) return [];

        var athleteUserId = await db.AthleteProfiles.AsNoTracking()
            .Where(x => x.Id == session.AthleteProfileId).Select(x => x.UserId).SingleAsync(ct);

        // One athlete's points are counted one attendance at a time, so two sessions marked at the
        // same moment cannot both claim the same milestone number.
        await db.Database.ExecuteSqlAsync(
            $"""select 1 from "Users" where "Id" = {athleteUserId} for update""", ct);

        if (await AddAsync(session.CoachId, athleteUserId, PointsRules.SessionAttended,
                PointsReason.SessionAttended, $"session:{session.Id}", ct) is null)
            return [];

        var count = await db.PointsEntries.CountAsync(
            x => x.AthleteUserId == athleteUserId && x.Reason == PointsReason.SessionAttended, ct) + 1;

        var paid = new List<PointsEntry>();
        foreach (var (points, key) in PointsRules.MilestonesFor(count))
            if (await AddAsync(session.CoachId, athleteUserId, points, PointsReason.SessionMilestone, key, ct,
                    note: $"Your {Ordinal(count)} session") is { } m)
                paid.Add(m);
        return paid;
    }

    /// <summary>
    /// Pays every session attended in the app since launch (not imported history, not follow-up
    /// calls) as if points had existed then: 50 each, and the milestones in the order the sessions
    /// were attended. Each line is dated when its session was attended. Safe to run again: sources
    /// already paid are skipped. Nothing is saved unless <paramref name="apply"/>; nobody is notified.
    /// </summary>
    public async Task<IReadOnlyList<(Guid AthleteUserId, string Name, int Sessions, int NewPoints)>> BackfillSessionsAsync(
        bool apply, CancellationToken ct)
    {
        var sessions = await (
            from session in db.Sessions.AsNoTracking()
            join profile in db.AthleteProfiles.AsNoTracking() on session.AthleteProfileId equals profile.Id
            join user in db.Users.AsNoTracking() on profile.UserId equals user.Id
            where session.Status == SessionStatus.Attended && !session.Imported
                  && session.DeliveryType != DeliveryType.FollowUpCall
            select new
            {
                session.Id, session.CoachId, AthleteUserId = user.Id, Name = user.FullName ?? user.Email,
                At = session.AttendedAtUtc ?? session.ScheduledEndUtc
            })
            .ToListAsync(ct);

        var result = new List<(Guid, string, int, int)>();
        foreach (var athlete in sessions.GroupBy(x => x.AthleteUserId))
        {
            var added = 0;
            var number = 0;
            foreach (var s in athlete.OrderBy(x => x.At).ThenBy(x => x.Id))
            {
                number++;
                if (await AddAsync(s.CoachId, s.AthleteUserId, PointsRules.SessionAttended, PointsReason.SessionAttended,
                        $"session:{s.Id}", ct, atUtc: s.At) is not null)
                    added += PointsRules.SessionAttended;
                foreach (var (points, key) in PointsRules.MilestonesFor(number))
                    if (await AddAsync(s.CoachId, s.AthleteUserId, points, PointsReason.SessionMilestone, key, ct,
                            note: $"Your {Ordinal(number)} session", atUtc: s.At) is { } m)
                        added += m.Points;
            }

            result.Add((athlete.Key, athlete.First().Name, number, added));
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
                PointsReason.SessionMilestone => $"{x.Note}: well done!",
                PointsReason.MonthlyReplies => $"For replying to Beyond Movement Today on {PointsRules.MonthlyReplyTarget} days or more last month.",
                _ => "Keep going!"
            },
            NotificationLinks.AthletePoints, x.Id, $"points:{x.Id}")), ct);
}

/// <summary>
/// Every morning at 9:00 Cairo time, every active athlete is called to reply to the day's
/// "Beyond Movement Today". Once a day at most (the dedup key is the date).
/// </summary>
public sealed class DailyTodayNotificationJob(AppDbContext db, NotificationPublisher publisher, IClock clock)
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

        var athletes = await db.Users.AsNoTracking()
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
public sealed class MonthlyRepliesBonusJob(AppDbContext db, PointsService points, PointsNotifications notifications, IClock clock)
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
