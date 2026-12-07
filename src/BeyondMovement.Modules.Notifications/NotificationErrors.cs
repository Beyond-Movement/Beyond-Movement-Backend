using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Notifications;

/// <summary>The stable error codes the app switches on. Renaming one is a contract change.</summary>
public static class NotificationErrors
{
    public static readonly Error NotificationNotFound =
        new("NOTIFICATION_NOT_FOUND", "That notification does not exist.", 404);

    public static readonly Error PushUnavailable =
        new("PUSH_UNAVAILABLE",
            "Push notifications are not set up on this server. Notifications still appear in the app.",
            503);

    public static readonly Error InvalidSubscription =
        new("PUSH_SUBSCRIPTION_INVALID",
            "Send the browser's PushSubscription: an https endpoint and keys.p256dh and keys.auth.", 400);

    public static readonly Error InvalidCursor =
        new("INVALID_CURSOR", "The cursor is not one this server issued.", 400);
}
