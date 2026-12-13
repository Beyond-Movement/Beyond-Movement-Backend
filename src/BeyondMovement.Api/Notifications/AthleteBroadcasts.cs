using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Notifications;

/// <summary>Notifications that go to all of a coach's athletes at once.</summary>
public sealed class AthleteBroadcasts(
    AppDbContext db,
    NotificationPublisher publisher,
    ILogger<AthleteBroadcasts> logger)
{
    /// <summary>The longest announcement text a notification carries; the app shows the rest.</summary>
    public const int PreviewLength = 160;

    /// <summary>The coach's athletes who can open the app: a paused one cannot.</summary>
    public IQueryable<Guid> ActiveAthletes(Guid coachId) =>
        db.Users.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.Role == UserRole.Athlete && x.Status == UserStatus.Active)
            .Select(x => x.Id);

    /// <summary>
    /// The coach announced something: every active athlete hears about it. Called after the
    /// announcement has committed; never throws.
    /// </summary>
    public async Task AnnouncedAsync(Announcement announcement, CancellationToken ct)
    {
        try
        {
            var athletes = await ActiveAthletes(announcement.CoachId).ToListAsync(ct);
            var body = announcement.Text.Length <= PreviewLength
                ? announcement.Text
                : announcement.Text[..(PreviewLength - 1)].TrimEnd() + "…";

            await publisher.PublishAsync(athletes.Select(userId => new NotificationDraft(
                userId, NotificationType.Announcement, "New announcement", body,
                NotificationLinks.AthleteHome, announcement.Id, $"announcement:{announcement.Id}")), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not notify athletes of announcement {AnnouncementId}", announcement.Id);
        }
    }
}

/// <summary>
/// Sunday morning, every active athlete with nothing booked for the coming week is reminded to
/// book their session. One a week at most, whatever retries or overlaps (the dedup key is the
/// date); an athlete who turned session reminders off is left alone.
/// </summary>
public sealed class WeeklyBookingReminderJob(
    AppDbContext db,
    NotificationPublisher publisher,
    IClock clock)
{
    public const string RecurringJobId = "notifications:weekly-booking-reminder";

    /// <summary>Sundays at 10:00, in <see cref="ScheduleTimeZone"/>.</summary>
    public const string Cron = "0 10 * * 0";
    public const string ScheduleTimeZone = "Africa/Cairo";

    public const string Title = "Book this week's session";
    public const string Body =
        "New week, new targets, same solid mentality. Don't forget to book your weekly mental session.";

    /// <summary>Booked anything starting within this long: no reminder.</summary>
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var weekEnd = now.Add(Week);

        var booked = from session in db.Sessions
                     where session.Status == SessionStatus.Scheduled
                           && session.ScheduledEndUtc > now && session.ScheduledStartUtc < weekEnd
                     join profile in db.AthleteProfiles on session.AthleteProfileId equals profile.Id
                     select profile.UserId;

        var optedOut = db.NotificationPreferences.Where(x => !x.SessionRemindersEnabled).Select(x => x.UserId);

        var athletes = await db.Users.AsNoTracking()
            .Where(x => x.Role == UserRole.Athlete && x.Status == UserStatus.Active)
            .Where(x => !booked.Contains(x.Id) && !optedOut.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync(ct);

        var week = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd");
        await publisher.PublishAsync(athletes.Select(userId => new NotificationDraft(
            userId, NotificationType.WeeklyBookingReminder, Title, Body,
            NotificationLinks.AthleteBook, null, $"weekly-booking:{week}")), ct);

        return athletes.Count;
    }
}
