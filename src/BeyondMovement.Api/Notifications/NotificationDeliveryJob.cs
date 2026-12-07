using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Push;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Api.Notifications;

/// <summary>
/// Delivers one stored notification by push and, for the important types, by email.
/// <para>
/// <b>Each channel keeps its own status on the row</b>, so a retry after a push failure never sends
/// the email a second time, and vice versa. A channel that is not <c>Pending</c> is finished.
/// </para>
/// <para>
/// Retry budget (architecture 10.6): push gets 3 attempts, email 5, over roughly six hours.
/// Permanent failures — an expired subscription, a refused message — end at once without spending
/// the budget. Whatever happens, the notification stays in the Notifications Centre.
/// </para>
/// </summary>
public sealed class NotificationDeliveryJob(
    AppDbContext db,
    IWebPushSender push,
    IEmailSender email,
    IOptions<EmailBrandingOptions> branding,
    IClock clock,
    ILogger<NotificationDeliveryJob> logger)
{
    public const int MaxPushAttempts = 3;
    public const int MaxEmailAttempts = 5;

    [AutomaticRetry(Attempts = MaxEmailAttempts - 1, DelaysInSeconds = [30, 300, 900, 3600],
        OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task DeliverAsync(Guid notificationId, CancellationToken ct) =>
        DeliverAsync(notificationId, ct, finalAttempt: false);

    public async Task DeliverAsync(Guid notificationId, CancellationToken ct, bool finalAttempt)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(x => x.Id == notificationId, ct);
        if (notification is null || notification.DeliveryFinished) return;

        var recipient = await db.Users.AsNoTracking()
            .Where(x => x.Id == notification.RecipientUserId)
            .Select(x => new { x.Email, x.Status })
            .SingleOrDefaultAsync(ct);

        var preferences = await db.NotificationPreferences.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == notification.RecipientUserId, ct);

        if (recipient is null || recipient.Status != UserStatus.Active)
        {
            // A paused account cannot open the app; telling its phone about the app is noise.
            if (notification.PushStatus == DeliveryStatus.Pending) notification.PushSkipped("Recipient is not active.");
            if (notification.EmailStatus == DeliveryStatus.Pending) notification.EmailSkipped("Recipient is not active.");
        }
        else
        {
            if (notification.PushStatus == DeliveryStatus.Pending)
                await PushAsync(notification, preferences?.PushEnabled ?? true, finalAttempt, ct);

            if (notification.EmailStatus == DeliveryStatus.Pending)
                await EmailAsync(notification, recipient.Email, preferences?.EmailEnabled ?? true, finalAttempt, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The user read or cleared it while it was being delivered. Delivery already happened;
            // reload so the statuses are recorded on top of their change.
            await RecordStatusesAsync(notification, ct);
        }

        // Throwing hands the remaining channel back to Hangfire's retry schedule.
        if (!notification.DeliveryFinished && !finalAttempt)
            throw new NotificationDeliveryPendingException(notification.Id);
    }

    private async Task PushAsync(Notification notification, bool enabled, bool finalAttempt, CancellationToken ct)
    {
        if (!push.IsConfigured) { notification.PushSkipped("Push is not configured on this server."); return; }
        if (!enabled) { notification.PushSkipped("The recipient turned push off."); return; }

        // A message read before its push was due needs no push (architecture 9.8). Opening a
        // conversation marks its message notifications read.
        if (notification.Type == NotificationType.ChatMessage && notification.IsRead)
        {
            notification.PushSkipped("Read in the app before the push was due.");
            return;
        }

        var devices = await db.PushSubscriptions
            .Where(x => x.UserId == notification.RecipientUserId)
            .ToListAsync(ct);

        if (devices.Count == 0) { notification.PushSkipped("No device has push turned on."); return; }

        var payload = new PushPayload(
            notification.Title, notification.Body, notification.Link, notification.Id,
            notification.SubjectId is { } subject ? $"{notification.Type}:{subject}" : notification.Id.ToString());

        var delivered = false;
        var transient = false;

        foreach (var device in devices)
        {
            var outcome = await push.SendAsync(new PushTarget(device.Endpoint, device.P256dh, device.Auth), payload, ct);
            switch (outcome)
            {
                case PushOutcome.Delivered:
                    delivered = true;
                    device.Delivered(clock.UtcNow);
                    break;
                case PushOutcome.SubscriptionExpired:
                    // Stale subscriptions are the main source of push noise and cost (10.2).
                    db.PushSubscriptions.Remove(device);
                    break;
                case PushOutcome.TransientFailure:
                    transient = true;
                    break;
            }
        }

        if (delivered) notification.PushSent(clock.UtcNow);
        else if (transient)
            notification.PushFailed("The push service could not be reached.",
                final: finalAttempt || notification.PushAttempts + 1 >= MaxPushAttempts);
        else notification.PushFailed("Every device refused the push or no longer exists.", final: true);
    }

    private async Task EmailAsync(Notification notification, string address, bool enabled, bool finalAttempt,
        CancellationToken ct)
    {
        if (!enabled) { notification.EmailSkipped("The recipient turned email off."); return; }

        var appUrl = branding.Value.AppUrl?.TrimEnd('/');
        var link = string.IsNullOrWhiteSpace(appUrl) ? null : appUrl + notification.Link;

        try
        {
            await email.SendAsync(
                EmailTemplates.Notification(address, notification.Title, notification.Body, link, branding.Value.ToBranding()),
                ct);
            notification.EmailSent(clock.UtcNow);
        }
        catch (EmailDeliveryException ex)
        {
            logger.LogWarning(ex, "Email for notification {NotificationId} failed", notification.Id);
            notification.EmailFailed("The mail server refused or could not be reached.",
                final: finalAttempt || notification.EmailAttempts + 1 >= MaxEmailAttempts);
        }
    }

    private async Task RecordStatusesAsync(Notification delivered, CancellationToken ct)
    {
        await db.Notifications.Where(x => x.Id == delivered.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.PushStatus, delivered.PushStatus)
                .SetProperty(x => x.PushAttempts, delivered.PushAttempts)
                .SetProperty(x => x.PushError, delivered.PushError)
                .SetProperty(x => x.PushedAtUtc, delivered.PushedAtUtc)
                .SetProperty(x => x.EmailStatus, delivered.EmailStatus)
                .SetProperty(x => x.EmailAttempts, delivered.EmailAttempts)
                .SetProperty(x => x.EmailError, delivered.EmailError)
                .SetProperty(x => x.EmailedAtUtc, delivered.EmailedAtUtc), ct);

        // Subscription changes (removals, last-success times) were part of the failed save.
        db.ChangeTracker.Entries<Notification>().ToList().ForEach(e => e.State = EntityState.Detached);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>A channel is still pending; Hangfire retries the job on its schedule.</summary>
public sealed class NotificationDeliveryPendingException(Guid notificationId)
    : Exception($"Notification {notificationId} still has a channel to deliver.");
