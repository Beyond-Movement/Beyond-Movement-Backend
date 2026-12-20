using BeyondMovement.Modules.Notifications.Domain;

namespace BeyondMovement.Modules.Notifications.Contracts;

/// <summary>One entry in the Notifications Centre.</summary>
/// <param name="Link">
/// The app path that opens the related screen for this user, e.g. <c>/admin/schedule/{id}</c>.
/// The app navigates to it as it is; it is never an absolute URL.
/// </param>
public sealed record NotificationResponse(
    Guid Id,
    NotificationType Type,
    string Title,
    string Body,
    string Link,
    Guid? SubjectId,
    DateTime CreatedAtUtc,
    DateTime? ReadAtUtc);

/// <summary>A page of the Centre, newest first, plus the unread count for the badge.</summary>
/// <param name="NextCursor">
/// Pass as <c>before</c> to read the next (older) page. Null when there is nothing older.
/// </param>
public sealed record NotificationPageResponse(
    IReadOnlyList<NotificationResponse> Items,
    int UnreadCount,
    string? NextCursor);

/// <param name="TodayRepliesEnabled">The coach's switch: hear about each athlete's first response to Beyond Movement Today. On by default. Only the coach's switch is used.</param>
public sealed record NotificationPreferencesResponse(
    bool PushEnabled,
    bool EmailEnabled,
    bool SessionRemindersEnabled,
    bool TodayRepliesEnabled);

/// <param name="TodayRepliesEnabled">Optional: left out (as older apps do), it keeps its current value.</param>
public sealed record UpdateNotificationPreferencesRequest(
    bool PushEnabled,
    bool EmailEnabled,
    bool SessionRemindersEnabled,
    bool? TodayRepliesEnabled = null);

/// <summary>The browser's PushSubscription, as <c>subscription.toJSON()</c> produces it.</summary>
public sealed record SavePushSubscriptionRequest(string Endpoint, PushSubscriptionKeys Keys);

public sealed record PushSubscriptionKeys(string P256dh, string Auth);

public sealed record DeletePushSubscriptionRequest(string Endpoint);

/// <summary>
/// What the browser needs to subscribe: the server's VAPID public key, base64url, to pass as
/// <c>applicationServerKey</c>.
/// </summary>
public sealed record PushConfigurationResponse(string PublicKey);
