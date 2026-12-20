namespace BeyondMovement.Modules.Notifications.Domain;

/// <summary>
/// What a notification is about. Travels as its name, so the app can pick an icon and the
/// contract advertises every value. Adding one is additive; renaming one is a breaking change.
/// </summary>
public enum NotificationType
{
    SessionBooked,
    SessionRescheduled,
    SessionCancelled,
    SessionReminder,
    ChatMessage,
    OneSessionRemaining,
    PackageDepleted,
    PurchaseRequested,
    PaymentConfirmed,
    PaymentReminder,
    ObservationRequested,
    ObservationAccepted,
    ObservationDeclined,
    Announcement,
    WeeklyBookingReminder,

    /// <summary>To a parent: the coach linked them to another child.</summary>
    ParentLinked,

    /// <summary>To the coach: a parent asked for a follow-up call.</summary>
    FollowUpRequested,

    /// <summary>To the parent: the coach accepted their follow-up call.</summary>
    FollowUpAccepted,

    /// <summary>To the parent: the coach declined their follow-up call.</summary>
    FollowUpDeclined,

    /// <summary>To athletes, every morning: today's "Beyond Movement Today" is waiting for a reply.</summary>
    BeyondMovementToday,

    /// <summary>To an athlete: they earned points (a coach award, a milestone or the monthly bonus).</summary>
    PointsEarned,

    /// <summary>
    /// To the coach, unless she switched it off: an athlete shared their first response to the
    /// day's "Beyond Movement Today". Edits to it are not told again.
    /// </summary>
    TodayReplyShared
}

/// <summary>
/// Where one channel's delivery stands. <see cref="Pending"/> is the only state a delivery
/// attempt acts on; every other state is final.
/// </summary>
public enum DeliveryStatus
{
    /// <summary>Not attempted yet, or attempted and due another try.</summary>
    Pending,

    /// <summary>Handed to the push service or the mail server.</summary>
    Sent,

    /// <summary>
    /// Deliberately not sent: the recipient turned the channel off, has no device subscribed,
    /// the channel is not configured, or (for chat) they read the message first.
    /// </summary>
    Skipped,

    /// <summary>Every attempt failed. The notification is still in the Notifications Centre.</summary>
    Failed
}

/// <summary>
/// One entry in a user's Notifications Centre, and the record of its push and email delivery.
/// <para>
/// <b>Persisted first, delivered second</b> (architecture section 10.1). The Centre reads these
/// rows, so a push that never arrives does not lose the notification: it is still in the app.
/// </para>
/// <para>
/// <b>Deduplicated by <see cref="DedupKey"/>.</b> A unique index on
/// <c>(RecipientUserId, DedupKey)</c> means the same event can be raised any number of times — a
/// replayed webhook, a retried request, a job that runs twice — and the recipient hears about it
/// once. The key names the event, never the moment it was noticed.
/// </para>
/// </summary>
public sealed class Notification
{
    public const int MaxTitleLength = 120;
    public const int MaxBodyLength = 500;
    public const int MaxLinkLength = 300;
    public const int MaxDedupKeyLength = 200;
    public const int MaxErrorLength = 500;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid RecipientUserId { get; private set; }
    public NotificationType Type { get; private set; }
    public string Title { get; private set; } = null!;
    public string Body { get; private set; } = null!;

    /// <summary>
    /// The app path that opens the related screen, e.g. <c>/athlete/sessions/{id}</c>. Built for
    /// the recipient's role, because an Admin and an athlete reach the same session by different
    /// routes. It is a path inside the PWA, never an absolute URL.
    /// </summary>
    public string Link { get; private set; } = null!;

    /// <summary>
    /// The thing the notification is about — a session, a conversation, a purchase. Lets one event
    /// clear its own notifications: opening a conversation marks its message notifications read.
    /// </summary>
    public Guid? SubjectId { get; private set; }

    public string DedupKey { get; private set; } = null!;

    /// <summary>Whether this type also goes out by email (the client's "important ones").</summary>
    public bool EmailWanted { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? ReadAtUtc { get; private set; }

    /// <summary>
    /// Set by Clear All. A cleared notification disappears from the Centre but the row stays, so
    /// its dedup key still stops the same event notifying again.
    /// </summary>
    public DateTime? ClearedAtUtc { get; private set; }

    public DeliveryStatus PushStatus { get; private set; } = DeliveryStatus.Pending;
    public int PushAttempts { get; private set; }
    public string? PushError { get; private set; }
    public DateTime? PushedAtUtc { get; private set; }

    public DeliveryStatus EmailStatus { get; private set; } = DeliveryStatus.Pending;
    public int EmailAttempts { get; private set; }
    public string? EmailError { get; private set; }
    public DateTime? EmailedAtUtc { get; private set; }

    public uint Version { get; private set; }

    private Notification() { }   // EF Core

    public static Notification Create(
        Guid recipientUserId, NotificationType type, string title, string body, string link,
        Guid? subjectId, string dedupKey, bool emailWanted, DateTime nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(link);
        ArgumentException.ThrowIfNullOrWhiteSpace(dedupKey);

        if (!link.StartsWith('/'))
            throw new ArgumentException("A notification link is a path inside the app.", nameof(link));

        return new Notification
        {
            RecipientUserId = recipientUserId,
            Type = type,
            Title = Clip(title.Trim(), MaxTitleLength),
            Body = Clip(body.Trim(), MaxBodyLength),
            Link = Clip(link, MaxLinkLength),
            SubjectId = subjectId,
            DedupKey = Clip(dedupKey, MaxDedupKeyLength),
            EmailWanted = emailWanted,
            EmailStatus = emailWanted ? DeliveryStatus.Pending : DeliveryStatus.Skipped,
            CreatedAtUtc = nowUtc
        };
    }

    public bool IsRead => ReadAtUtc is not null;

    /// <summary>Idempotent: reading a read notification keeps the first time it was read.</summary>
    public void MarkRead(DateTime nowUtc) => ReadAtUtc ??= nowUtc;

    public void Clear(DateTime nowUtc)
    {
        ClearedAtUtc ??= nowUtc;
        ReadAtUtc ??= nowUtc;
    }

    public void PushSent(DateTime nowUtc)
    {
        PushAttempts++;
        PushStatus = DeliveryStatus.Sent;
        PushedAtUtc = nowUtc;
        PushError = null;
    }

    public void PushSkipped(string reason)
    {
        PushStatus = DeliveryStatus.Skipped;
        PushError = Clip(reason, MaxErrorLength);
    }

    /// <summary>Records a failed attempt. <paramref name="final"/> ends retrying.</summary>
    public void PushFailed(string error, bool final)
    {
        PushAttempts++;
        PushError = Clip(error, MaxErrorLength);
        if (final) PushStatus = DeliveryStatus.Failed;
    }

    public void EmailSent(DateTime nowUtc)
    {
        EmailAttempts++;
        EmailStatus = DeliveryStatus.Sent;
        EmailedAtUtc = nowUtc;
        EmailError = null;
    }

    public void EmailSkipped(string reason)
    {
        EmailStatus = DeliveryStatus.Skipped;
        EmailError = Clip(reason, MaxErrorLength);
    }

    public void EmailFailed(string error, bool final)
    {
        EmailAttempts++;
        EmailError = Clip(error, MaxErrorLength);
        if (final) EmailStatus = DeliveryStatus.Failed;
    }

    public bool DeliveryFinished => PushStatus != DeliveryStatus.Pending && EmailStatus != DeliveryStatus.Pending;

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}

/// <summary>
/// One browser's Web Push subscription. A user has one per device they allowed notifications on.
/// <para>
/// The endpoint is unique: a browser re-subscribing (or a second person signing in on the same
/// phone) takes the row over rather than duplicating it, so one device never gets a push twice
/// and never gets the previous user's.
/// </para>
/// </summary>
public sealed class PushSubscription
{
    public const int MaxEndpointLength = 1000;
    public const int MaxKeyLength = 200;
    public const int MaxUserAgentLength = 300;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid UserId { get; private set; }
    public string Endpoint { get; private set; } = null!;
    public string P256dh { get; private set; } = null!;
    public string Auth { get; private set; } = null!;
    public string? UserAgent { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? LastSuccessAtUtc { get; private set; }

    private PushSubscription() { }   // EF Core

    public static PushSubscription Create(Guid userId, string endpoint, string p256dh, string auth,
        string? userAgent, DateTime nowUtc) => new()
    {
        UserId = userId,
        Endpoint = endpoint,
        P256dh = p256dh,
        Auth = auth,
        UserAgent = Truncate(userAgent),
        CreatedAtUtc = nowUtc,
        UpdatedAtUtc = nowUtc
    };

    /// <summary>The browser re-subscribed, possibly for a different signed-in user.</summary>
    public void Renew(Guid userId, string p256dh, string auth, string? userAgent, DateTime nowUtc)
    {
        UserId = userId;
        P256dh = p256dh;
        Auth = auth;
        UserAgent = Truncate(userAgent);
        UpdatedAtUtc = nowUtc;
    }

    public void Delivered(DateTime nowUtc) => LastSuccessAtUtc = nowUtc;

    private static string? Truncate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= MaxUserAgentLength ? value : value[..MaxUserAgentLength];
}

/// <summary>
/// A user's notification switches, from Settings. A user with no row has every switch on.
/// <para>
/// These govern the optional channels only. The Notifications Centre always records everything:
/// switching push off stops the phone buzzing, it does not hide what happened. Session reminders
/// are the exception — turning them off means they are not created at all, because a reminder
/// is only useful as an interruption.
/// </para>
/// </summary>
public sealed class NotificationPreference
{
    public Guid UserId { get; private set; }
    public bool PushEnabled { get; private set; } = true;
    public bool EmailEnabled { get; private set; } = true;
    public bool SessionRemindersEnabled { get; private set; } = true;

    /// <summary>The coach's: hear about each athlete's first response to Beyond Movement Today. On unless she turns it off.</summary>
    public bool TodayRepliesEnabled { get; private set; } = true;

    public DateTime UpdatedAtUtc { get; private set; }

    private NotificationPreference() { }   // EF Core

    public static NotificationPreference Defaults(Guid userId, DateTime nowUtc) =>
        new() { UserId = userId, UpdatedAtUtc = nowUtc };

    /// <param name="todayReplies">Null keeps the current value: an older app does not send it.</param>
    public void Update(bool push, bool email, bool sessionReminders, bool? todayReplies, DateTime nowUtc)
    {
        PushEnabled = push;
        EmailEnabled = email;
        SessionRemindersEnabled = sessionReminders;
        TodayRepliesEnabled = todayReplies ?? TodayRepliesEnabled;
        UpdatedAtUtc = nowUtc;
    }
}
