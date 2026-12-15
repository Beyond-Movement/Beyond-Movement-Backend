using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Notifications;

/// <summary>
/// Turns the scheduling outbox into notifications: every booking, reschedule and cancellation —
/// whether it came from Calendly's webhook, the reconciliation job or this API — is a
/// <see cref="SchedulingChange"/> row, written in the same transaction as the session change. This
/// job reads the unpublished ones and tells the athlete and the coach.
/// <para>
/// Reading the outbox, rather than notifying from each of the three places sessions change, is what
/// makes it impossible to change a session without the notification: the row and the change commit
/// together or not at all.
/// </para>
/// </summary>
public sealed class SchedulingChangeNotificationJob(
    AppDbContext db,
    NotificationAudience audience,
    NotificationPublisher publisher,
    IClock clock,
    ILogger<SchedulingChangeNotificationJob> logger)
{
    public const string RecurringJobId = "notifications:scheduling-changes";
    public const int BatchSize = 100;

    /// <summary>
    /// A change older than this when first seen is history, not news — the job was down, or the
    /// row predates notifications. It is marked published without telling anyone.
    /// </summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 120)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var changes = await db.SchedulingChanges
            .Where(x => x.PublishedAtUtc == null)
            .OrderBy(x => x.OccurredAtUtc)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var change in changes)
        {
            try
            {
                await PublishAsync(change, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad row must not stall the outbox behind it. The publisher dedups, so the
                // worst case for a row that half-published is that it is marked done.
                logger.LogError(ex, "Scheduling change {ChangeId} could not be published", change.Id);
            }

            change.MarkPublished(now);
        }

        await db.SaveChangesAsync(ct);
        return changes.Count;
    }

    private async Task PublishAsync(SchedulingChange change, DateTime now, CancellationToken ct)
    {
        if (now - change.OccurredAtUtc > StaleAfter) return;

        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == change.SessionId, ct);
        if (session is null) return;

        // Nobody needs to hear that a session which already started was booked or moved.
        if (change.Type != SchedulingChangeType.Cancelled && session.ScheduledStartUtc <= now) return;

        var parties = await audience.SessionPartiesAsync(session, ct);
        if (parties is not { } p) return;

        var drafts = new List<NotificationDraft>();

        foreach (var recipient in new[] { p.Athlete, p.Coach })
        {
            if (recipient.UserId == change.InitiatedByUserId)
            {
                // The athlete did it: they don't need telling, but their parents do.
                if (recipient.UserId == p.Athlete.UserId)
                    drafts.Add(Draft(change, session, recipient, p.Athlete, now) with { ParentsOnly = true });
                continue;
            }
            drafts.Add(Draft(change, session, recipient, p.Athlete, now));
        }

        await publisher.PublishAsync(drafts, ct);
    }

    private static NotificationDraft Draft(SchedulingChange change, Session session, NotificationPerson recipient,
        NotificationPerson athlete, DateTime now)
    {
        var when = NotificationText.When(session.ScheduledStartUtc, recipient.TimeZone, now);
        var kind = session.DeliveryType == DeliveryType.Observation
            ? session.ObservationKind == ObservationKind.Online ? "online observation" : "match observation"
            : NotificationText.Kind(session.DeliveryType);
        var forCoach = recipient.Role == UserRole.Admin;

        var aKind = NotificationText.WithArticle(kind);

        var (type, title, body) = change.Type switch
        {
            SchedulingChangeType.Booked => forCoach
                ? (NotificationType.SessionBooked, "New session booked", $"{athlete.Name} booked {aKind} for {when}.")
                : (NotificationType.SessionBooked, "Session booked", $"Your {kind} is booked for {when}."),
            SchedulingChangeType.Rescheduled => forCoach
                ? (NotificationType.SessionRescheduled, "Session rescheduled", $"{athlete.Name}'s {kind} moved to {when}.")
                : (NotificationType.SessionRescheduled, "Session rescheduled", $"Your {kind} moved to {when}."),
            _ => forCoach
                ? (NotificationType.SessionCancelled, "Session cancelled", $"{athlete.Name}'s {kind} on {when} was cancelled.")
                : (NotificationType.SessionCancelled, "Session cancelled", $"Your {kind} on {when} was cancelled.")
        };

        // The coach hears how the athlete changed it: inside 24 hours, or around the app through
        // Calendly's own email links. Flagged and counted - no penalty is applied.
        if (forCoach && change.ChangedBy == SchedulingActor.Athlete && change.Type != SchedulingChangeType.Booked)
        {
            if (change.Late)
                title = change.Type == SchedulingChangeType.Cancelled ? "Late cancellation" : "Late reschedule";
            if (!change.ViaApp)
                body = body.TrimEnd('.') + " - through Calendly, not the app.";
        }

        return new NotificationDraft(recipient.UserId, type, title, body,
            NotificationLinks.Session(recipient, session.Id), session.Id, $"scheduling-change:{change.Id}");
    }
}

/// <summary>
/// Reminds the athlete and the coach of a session a day before and an hour before (architecture
/// 10.4). Runs every 15 minutes; each reminder is keyed by session and kind, so overlapping runs
/// and restarts send it once.
/// <para>
/// A reminder for a session booked closer than its lead time is skipped — someone who booked this
/// afternoon's session at lunch has just been told about it. Reminders follow the session: a
/// reschedule re-arms them against the new time, and a cancelled session gets none. People who
/// turned session reminders off in Settings get none at all, not even in the Centre.
/// </para>
/// </summary>
public sealed class SessionReminderJob(
    AppDbContext db,
    NotificationAudience audience,
    NotificationPublisher publisher,
    IClock clock)
{
    public const string RecurringJobId = "notifications:session-reminders";

    private static readonly (string Key, TimeSpan Lead, TimeSpan Floor)[] Reminders =
    [
        // Observations only, for the coach: two days to plan getting to a match.
        ("2d", TimeSpan.FromHours(48), TimeSpan.FromHours(24)),
        ("24h", TimeSpan.FromHours(24), TimeSpan.FromHours(1)),
        ("1h", TimeSpan.FromHours(1), TimeSpan.Zero)
    ];

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var horizon = now.AddHours(48);

        var sessions = await db.Sessions.AsNoTracking()
            .Where(x => x.Status == SessionStatus.Scheduled && x.ScheduledStartUtc > now && x.ScheduledStartUtc <= horizon)
            .ToListAsync(ct);

        var drafts = new List<NotificationDraft>();
        var optedOut = new Dictionary<Guid, bool>();

        // When each session was last booked or moved: a session rescheduled to this afternoon
        // was announced by its "rescheduled" notification, exactly like a fresh booking.
        var ids = sessions.Select(x => x.Id).ToArray();
        var lastMoved = await db.SchedulingChanges.AsNoTracking()
            .Where(x => ids.Contains(x.SessionId) && x.Type == SchedulingChangeType.Rescheduled)
            .GroupBy(x => x.SessionId)
            .Select(g => new { SessionId = g.Key, At = g.Max(x => x.OccurredAtUtc) })
            .ToDictionaryAsync(x => x.SessionId, x => x.At, ct);

        foreach (var session in sessions)
        {
            var untilStart = session.ScheduledStartUtc - now;

            // The single reminder this session is due, if any: the 1-hour one inside the last hour,
            // otherwise the 24-hour one.
            var due = Reminders.FirstOrDefault(r => untilStart <= r.Lead && untilStart > r.Floor);
            if (due.Key is null) continue;
            var twoDay = due.Key == "2d";
            if (twoDay && session.DeliveryType != DeliveryType.Observation) continue;

            // Booked or moved inside the lead time: that notification was the reminder.
            var announced = lastMoved.TryGetValue(session.Id, out var moved) && moved > session.CreatedAtUtc
                ? moved
                : session.CreatedAtUtc;
            if (session.ScheduledStartUtc - announced < due.Lead) continue;

            var parties = await audience.SessionPartiesAsync(session, ct);
            if (parties is not { } p) continue;

            foreach (var recipient in twoDay ? new[] { p.Coach } : new[] { p.Athlete, p.Coach })
            {
                if (!optedOut.TryGetValue(recipient.UserId, out var off))
                {
                    off = await db.NotificationPreferences.AsNoTracking()
                        .AnyAsync(x => x.UserId == recipient.UserId && !x.SessionRemindersEnabled, ct);
                    optedOut[recipient.UserId] = off;
                }
                if (off) continue;

                var when = NotificationText.When(session.ScheduledStartUtc, recipient.TimeZone, now);
                var kind = session.DeliveryType == DeliveryType.Observation
                    ? session.ObservationKind == ObservationKind.Online ? "online observation" : "match observation"
                    : NotificationText.Kind(session.DeliveryType);
                var body = recipient.Role == UserRole.Admin
                    ? $"{Capitalise(kind)} with {p.Athlete.Name} {when}."
                    : $"Your {kind} is {when}.";

                // Keyed by the start time too, so a reschedule re-arms the reminder for the new time.
                drafts.Add(new NotificationDraft(recipient.UserId, NotificationType.SessionReminder,
                    due.Key switch
                    {
                        "1h" => "Session in an hour",
                        "2d" => "Observation in two days",
                        _ => "Upcoming session"
                    }, body,
                    NotificationLinks.Session(recipient, session.Id), session.Id,
                    $"session:{session.Id}:reminder:{due.Key}:{session.ScheduledStartUtc.Ticks}"));
            }
        }

        await publisher.PublishAsync(drafts, ct);
        return drafts.Count;
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
