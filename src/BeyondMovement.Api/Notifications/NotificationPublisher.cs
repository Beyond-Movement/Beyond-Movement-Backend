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
    TimeSpan? DeliveryDelay = null);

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

    public async Task PublishAsync(IEnumerable<NotificationDraft> drafts, CancellationToken ct = default)
    {
        foreach (var draft in drafts)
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
