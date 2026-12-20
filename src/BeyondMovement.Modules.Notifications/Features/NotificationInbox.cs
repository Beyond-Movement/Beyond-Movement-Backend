using System.Globalization;
using System.Text;
using BeyondMovement.Modules.Notifications.Contracts;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Notifications.Persistence;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Modules.Notifications.Features;

/// <summary>
/// The Notifications Centre and the user's own switches: read, mark read, clear, preferences and
/// device subscriptions.
/// <para>
/// <b>Every method takes the caller's user id and every query filters on it.</b> Another user's
/// notification is not found rather than refused, so a guessed id is a 404 that reveals nothing.
/// </para>
/// </summary>
public sealed class NotificationInbox(INotificationsDbContext db, IClock clock)
{
    public const int DefaultPageSize = 30;
    public const int MaxPageSize = 100;

    /// <summary>
    /// A page of visible notifications, newest first, with a keyset cursor. Keyset rather than
    /// offset because new notifications arrive at the top while the user scrolls, and offset
    /// paging would then show one entry twice.
    /// </summary>
    public async Task<Result<NotificationPageResponse>> ListAsync(
        Guid userId, string? before, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit <= 0 ? DefaultPageSize : limit, 1, MaxPageSize);

        var query = Visible(userId);

        if (!string.IsNullOrWhiteSpace(before))
        {
            if (!TryDecodeCursor(before, out var createdAt, out var id))
                return Result<NotificationPageResponse>.Failure(NotificationErrors.InvalidCursor);

            query = query.Where(x => x.CreatedAtUtc < createdAt
                                     || (x.CreatedAtUtc == createdAt && x.Id.CompareTo(id) < 0));
        }

        var rows = await query
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Take(limit + 1)
            .ToListAsync(ct);

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        var unread = await UnreadCountAsync(userId, ct);

        return Result<NotificationPageResponse>.Success(new NotificationPageResponse(
            [.. rows.Select(ToResponse)],
            unread,
            hasMore ? EncodeCursor(rows[^1]) : null));
    }

    public Task<int> UnreadCountAsync(Guid userId, CancellationToken ct = default) =>
        Visible(userId).CountAsync(x => x.ReadAtUtc == null, ct);

    public async Task<Result<NotificationResponse>> MarkReadAsync(
        Guid userId, Guid notificationId, CancellationToken ct = default)
    {
        var row = await db.Notifications.SingleOrDefaultAsync(
            x => x.Id == notificationId && x.RecipientUserId == userId && x.ClearedAtUtc == null, ct);

        if (row is null)
            return Result<NotificationResponse>.Failure(NotificationErrors.NotificationNotFound);

        row.MarkRead(clock.UtcNow);
        await SaveIgnoringRaceAsync(ct);

        return Result<NotificationResponse>.Success(ToResponse(row));
    }

    /// <returns>How many notifications changed.</returns>
    public async Task<int> MarkAllReadAsync(Guid userId, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        return await db.Notifications
            .Where(x => x.RecipientUserId == userId && x.ReadAtUtc == null && x.ClearedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadAtUtc, now), ct);
    }

    /// <summary>
    /// Clear All. The rows stay — only hidden — so their dedup keys keep the same events from
    /// notifying again.
    /// </summary>
    public async Task<int> ClearAllAsync(Guid userId, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        return await db.Notifications
            .Where(x => x.RecipientUserId == userId && x.ClearedAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ClearedAtUtc, now)
                .SetProperty(x => x.ReadAtUtc, x => x.ReadAtUtc ?? now), ct);
    }

    /// <summary>
    /// Marks read every notification about <paramref name="subjectId"/> — used when a conversation
    /// is opened, so its message notifications stop counting as unread.
    /// </summary>
    /// <param name="createdUpToUtc">Only notifications created at or before this moment.</param>
    public async Task<int> MarkSubjectReadAsync(Guid userId, Guid subjectId, DateTime createdUpToUtc,
        CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        return await db.Notifications
            .Where(x => x.RecipientUserId == userId && x.SubjectId == subjectId && x.ReadAtUtc == null
                        && x.CreatedAtUtc <= createdUpToUtc)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadAtUtc, now), ct);
    }

    // ------------------------------------------------------------- preferences

    public async Task<NotificationPreferencesResponse> GetPreferencesAsync(Guid userId, CancellationToken ct = default)
    {
        var row = await db.NotificationPreferences.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId, ct);
        return row is null
            ? new NotificationPreferencesResponse(true, true, true, true)
            : ToResponse(row);
    }

    public async Task<NotificationPreferencesResponse> UpdatePreferencesAsync(
        Guid userId, UpdateNotificationPreferencesRequest request, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var row = await db.NotificationPreferences.SingleOrDefaultAsync(x => x.UserId == userId, ct);

        if (row is null)
        {
            row = NotificationPreference.Defaults(userId, now);
            db.NotificationPreferences.Add(row);
        }

        row.Update(request.PushEnabled, request.EmailEnabled, request.SessionRemindersEnabled, request.TodayRepliesEnabled, now);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (db.NotificationPreferences.Local.Contains(row))
        {
            // Two first-time saves raced and the other inserted the row. Apply ours on top of it.
            return await RetryUpdateAsync(userId, request, ct);
        }

        return ToResponse(row);
    }

    private static NotificationPreferencesResponse ToResponse(NotificationPreference row) =>
        new(row.PushEnabled, row.EmailEnabled, row.SessionRemindersEnabled, row.TodayRepliesEnabled);

    private async Task<NotificationPreferencesResponse> RetryUpdateAsync(
        Guid userId, UpdateNotificationPreferencesRequest request, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await db.NotificationPreferences.Where(x => x.UserId == userId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.PushEnabled, request.PushEnabled)
                .SetProperty(x => x.EmailEnabled, request.EmailEnabled)
                .SetProperty(x => x.SessionRemindersEnabled, request.SessionRemindersEnabled)
                .SetProperty(x => x.TodayRepliesEnabled, x => request.TodayRepliesEnabled ?? x.TodayRepliesEnabled)
                .SetProperty(x => x.UpdatedAtUtc, now), ct);

        return ToResponse(await db.NotificationPreferences.AsNoTracking().SingleAsync(x => x.UserId == userId, ct));
    }

    // ------------------------------------------------------- push subscriptions

    /// <summary>
    /// Saves this browser's subscription for <paramref name="userId"/>. Idempotent, and a browser
    /// that was subscribed for somebody else moves to this user: the device now belongs to whoever
    /// signed in on it.
    /// </summary>
    public async Task SaveSubscriptionAsync(
        Guid userId, SavePushSubscriptionRequest request, string? userAgent, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var endpoint = request.Endpoint.Trim();
        var row = await db.PushSubscriptions.SingleOrDefaultAsync(x => x.Endpoint == endpoint, ct);

        if (row is null)
        {
            db.PushSubscriptions.Add(PushSubscription.Create(
                userId, endpoint, request.Keys.P256dh.Trim(), request.Keys.Auth.Trim(), userAgent, now));
        }
        else
        {
            row.Renew(userId, request.Keys.P256dh.Trim(), request.Keys.Auth.Trim(), userAgent, now);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The same browser subscribed twice at once and the other request inserted first.
            // Its row says the same thing ours would.
        }
    }

    /// <summary>
    /// Removes this browser's subscription, but only if it is the caller's: signing out on a
    /// phone must not be able to unsubscribe a device that has since moved to another user.
    /// </summary>
    public Task<int> DeleteSubscriptionAsync(Guid userId, string endpoint, CancellationToken ct = default) =>
        db.PushSubscriptions
            .Where(x => x.UserId == userId && x.Endpoint == endpoint.Trim())
            .ExecuteDeleteAsync(ct);

    // ----------------------------------------------------------------- helpers

    private IQueryable<Notification> Visible(Guid userId) =>
        db.Notifications.AsNoTracking().Where(x => x.RecipientUserId == userId && x.ClearedAtUtc == null);

    private async Task SaveIgnoringRaceAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* read twice at once; both said the same thing */ }
    }

    public static NotificationResponse ToResponse(Notification x) => new(
        x.Id, x.Type, x.Title, x.Body, x.Link, x.SubjectId, x.CreatedAtUtc, x.ReadAtUtc);

    // A cursor is opaque to the client: base64url of "ticks:id".
    private static string EncodeCursor(Notification x) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
                $"{x.CreatedAtUtc.Ticks.ToString(CultureInfo.InvariantCulture)}:{x.Id:N}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecodeCursor(string cursor, out DateTime createdAt, out Guid id)
    {
        createdAt = default;
        id = default;

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(':');

            if (parts.Length != 2
                || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                || !Guid.TryParseExact(parts[1], "N", out id))
                return false;

            createdAt = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
