using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BeyondMovement.Api.Notifications;

/// <summary>Something one person should hear about.</summary>
/// <param name="DedupKey">
/// Names the event, not the moment: the same key for the same recipient is stored once, so raising
/// an event twice — a retried request, a replayed webhook, a job that overlaps itself — notifies once.
/// </param>
/// <param name="DeliveryDelay">
/// How long to wait before pushing. Chat uses a few seconds so a message read straight away never
/// buzzes the phone (architecture 9.8).
/// </param>
public sealed record NotificationDraft(
    Guid RecipientUserId,
    NotificationType Type,
    string Title,
    string Body,
    string Link,
    Guid? SubjectId,
    string DedupKey,
    TimeSpan? DeliveryDelay = null)
{
    /// <summary>For an athlete's parents only: the athlete themself is not told (they did it).</summary>
    public bool ParentsOnly { get; init; }
}

/// <summary>
/// Records notifications and hands them to delivery.
/// <para>
/// <b>Called after the triggering change has committed, and never throws.</b> A notification is a
/// consequence of something that already happened; failing to record one must not turn a confirmed
/// payment or a sent message into an error the user retries. Failures are logged instead.
/// </para>
/// <para>
/// Each draft is saved in its own short-lived database scope, so a duplicate — refused by the
/// unique index — never leaves a failed insert tracked in the caller's context, where the caller's
/// next save would try it again.
/// </para>
/// </summary>
public sealed class NotificationPublisher(
    IServiceScopeFactory scopes,
    INotificationDispatcher dispatcher,
    IClock clock,
    ILogger<NotificationPublisher> logger)
{
    /// <summary>The client's "important ones" — these also go by email.</summary>
    public static readonly IReadOnlySet<NotificationType> EmailTypes = new HashSet<NotificationType>
    {
        NotificationType.OneSessionRemaining,
        NotificationType.PackageDepleted,
        NotificationType.PurchaseRequested,
        NotificationType.PaymentConfirmed,
        NotificationType.PaymentReminder
    };

    /// <summary>
    /// What a parent also hears about their child: sessions, packages and payments, observation
    /// answers and announcements. Never chat, never tasks.
    /// </summary>
    public static readonly IReadOnlySet<NotificationType> ParentCopyTypes = new HashSet<NotificationType>
    {
        NotificationType.SessionBooked,
        NotificationType.SessionRescheduled,
        NotificationType.SessionCancelled,
        NotificationType.SessionReminder,
        NotificationType.OneSessionRemaining,
        NotificationType.PackageDepleted,
        NotificationType.PaymentConfirmed,
        NotificationType.PaymentReminder,
        NotificationType.ObservationAccepted,
        NotificationType.ObservationDeclined,
        NotificationType.Announcement,
        NotificationType.PointsEarned
    };

    public async Task PublishAsync(IEnumerable<NotificationDraft> drafts, CancellationToken ct = default)
    {
        var all = drafts.ToList();
        try
        {
            all = await WithParentsAsync(all, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The athletes' own notifications still go; only their parents' copies are lost.
            logger.LogError(ex, "Could not work out parents' copies of {Count} notifications", all.Count);
        }

        foreach (var draft in all)
        {
            try
            {
                var id = await StoreAsync(draft, ct);
                if (id is { } stored) await dispatcher.DispatchAsync(stored, draft.DeliveryDelay, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not record {Type} notification for {UserId}",
                    draft.Type, draft.RecipientUserId);
            }
        }
    }

    public Task PublishAsync(NotificationDraft draft, CancellationToken ct = default) =>
        PublishAsync([draft], ct);

    /// <summary>
    /// The drafts, plus a copy for each parent of an athlete they are addressed to (of the
    /// <see cref="ParentCopyTypes"/>): worded with the child's name and linking into the parent's
    /// app for that child. A follow-up call is the parent's: its notifications go to the parents
    /// instead of the athlete.
    /// </summary>
    private async Task<List<NotificationDraft>> WithParentsAsync(List<NotificationDraft> drafts, CancellationToken ct)
    {
        var recipients = drafts.Where(d => ParentCopyTypes.Contains(d.Type)).Select(d => d.RecipientUserId).Distinct().ToList();
        if (recipients.Count == 0) return drafts;

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var athletes = await (
            from profile in db.AthleteProfiles.AsNoTracking()
            join user in db.Users.AsNoTracking() on profile.UserId equals user.Id
            where recipients.Contains(user.Id) && user.Role == UserRole.Athlete
            select new { user.Id, ProfileId = profile.Id, Name = user.FullName ?? user.Email })
            .ToListAsync(ct);
        if (athletes.Count == 0) return drafts;

        var profileIds = athletes.Select(x => x.ProfileId).ToList();
        var links = await db.ParentLinks.AsNoTracking()
            .Where(x => profileIds.Contains(x.AthleteProfileId))
            .Select(x => new { x.AthleteProfileId, x.ParentUserId })
            .ToListAsync(ct);

        var parentIds = links.Select(x => x.ParentUserId).Distinct().ToList();
        var noReminders = (await db.NotificationPreferences.AsNoTracking()
            .Where(x => parentIds.Contains(x.UserId) && !x.SessionRemindersEnabled)
            .Select(x => x.UserId).ToListAsync(ct)).ToHashSet();

        var subjects = drafts.Where(d => d.SubjectId is not null).Select(d => d.SubjectId!.Value).Distinct().ToList();
        var followUpCalls = (await db.Sessions.AsNoTracking()
            .Where(x => subjects.Contains(x.Id) && x.DeliveryType == DeliveryType.FollowUpCall)
            .Select(x => x.Id).ToListAsync(ct)).ToHashSet();

        var result = new List<NotificationDraft>(drafts.Count);
        foreach (var draft in drafts)
        {
            var athlete = ParentCopyTypes.Contains(draft.Type)
                ? athletes.FirstOrDefault(x => x.Id == draft.RecipientUserId)
                : null;
            if (athlete is null)
            {
                if (!draft.ParentsOnly) result.Add(draft);
                continue;
            }

            var followUp = draft.SubjectId is { } subject && followUpCalls.Contains(subject);
            if (!followUp && !draft.ParentsOnly) result.Add(draft);

            foreach (var parentId in links.Where(x => x.AthleteProfileId == athlete.ProfileId).Select(x => x.ParentUserId))
            {
                if (draft.Type == NotificationType.SessionReminder && noReminders.Contains(parentId)) continue;

                var body = followUp ? draft.Body : $"{athlete.Name}: {draft.Body}";
                if (draft.Type == NotificationType.PackageDepleted)
                    body += " You can also request your monthly follow-up call.";

                result.Add(draft with
                {
                    ParentsOnly = false,
                    RecipientUserId = parentId,
                    Body = body,
                    Link = NotificationLinks.ForParent(draft.Link, athlete.ProfileId),
                    // Announcements are one per coach, not per child: a parent of two hears it once.
                    DedupKey = draft.Type == NotificationType.Announcement ? $"{draft.DedupKey}:parent" : $"{draft.DedupKey}:parent:{athlete.ProfileId}"
                });
            }
        }

        return result;
    }

    /// <returns>The new notification's id, or null when this event was already recorded.</returns>
    private async Task<Guid?> StoreAsync(NotificationDraft draft, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (await db.Notifications.AnyAsync(
                x => x.RecipientUserId == draft.RecipientUserId && x.DedupKey == draft.DedupKey, ct))
            return null;

        var notification = Notification.Create(
            draft.RecipientUserId, draft.Type, draft.Title, draft.Body, draft.Link, draft.SubjectId,
            draft.DedupKey, EmailTypes.Contains(draft.Type), clock.UtcNow);

        db.Notifications.Add(notification);

        try
        {
            await db.SaveChangesAsync(ct);
            return notification.Id;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Raised twice at once; the other insert won. That one is being delivered.
            return null;
        }
    }
}

/// <summary>Hands a stored notification to delivery, now or after a delay.</summary>
public interface INotificationDispatcher
{
    Task DispatchAsync(Guid notificationId, TimeSpan? delay, CancellationToken ct);
}

/// <summary>Production: a Hangfire job, retried on transient failure, surviving restarts.</summary>
public sealed class HangfireNotificationDispatcher(IBackgroundJobClient jobs) : INotificationDispatcher
{
    public Task DispatchAsync(Guid notificationId, TimeSpan? delay, CancellationToken ct)
    {
        if (delay is { } wait && wait > TimeSpan.Zero)
            jobs.Schedule<NotificationDeliveryJob>(j => j.DeliverAsync(notificationId, CancellationToken.None), wait);
        else
            jobs.Enqueue<NotificationDeliveryJob>(j => j.DeliverAsync(notificationId, CancellationToken.None));

        return Task.CompletedTask;
    }
}

/// <summary>
/// With background jobs switched off (tests, a laptop without Hangfire) delivery happens at once,
/// in the request, and is attempted once. Any delay is ignored.
/// </summary>
public sealed class InlineNotificationDispatcher(IServiceScopeFactory scopes, ILogger<InlineNotificationDispatcher> logger)
    : INotificationDispatcher
{
    public async Task DispatchAsync(Guid notificationId, TimeSpan? delay, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        try
        {
            await scope.ServiceProvider.GetRequiredService<NotificationDeliveryJob>()
                .DeliverAsync(notificationId, ct, finalAttempt: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Inline delivery of notification {NotificationId} failed", notificationId);
        }
    }
}
