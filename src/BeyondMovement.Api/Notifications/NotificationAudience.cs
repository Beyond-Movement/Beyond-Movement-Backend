using System.Globalization;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Notifications;

/// <summary>Who a notification is for, with what it needs to be worded for them.</summary>
/// <param name="TimeZone">
/// The zone times are written in. An athlete whose device never reported one (still the default
/// <c>UTC</c>) gets their coach's zone instead: the coach and their athletes are in the same city,
/// and "10:00" in the wrong zone is worse than no time at all.
/// </param>
public sealed record NotificationPerson(Guid UserId, UserRole Role, string Name, string TimeZone, Guid CoachId);

/// <summary>
/// Resolves the people on either side of an event. Spans Identity, Athletes and Scheduling, so it
/// lives in the composition root and reads only.
/// </summary>
public sealed class NotificationAudience(AppDbContext db)
{
    public async Task<NotificationPerson?> PersonAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => new { x.Id, x.Role, x.FullName, x.Email, x.TimeZone, x.CoachId })
            .SingleOrDefaultAsync(ct);

        if (user is null) return null;

        var zone = user.TimeZone;
        if (user.Role == UserRole.Athlete && string.Equals(zone, "UTC", StringComparison.Ordinal))
        {
            zone = await db.Users.AsNoTracking()
                .Where(x => x.Id == user.CoachId)
                .Select(x => x.TimeZone)
                .SingleOrDefaultAsync(ct) ?? zone;
        }

        return new NotificationPerson(user.Id, user.Role, DisplayName(user.FullName, user.Email), zone, user.CoachId);
    }

    public async Task<NotificationPerson?> AthleteByProfileAsync(Guid athleteProfileId, CancellationToken ct)
    {
        var userId = await db.AthleteProfiles.AsNoTracking()
            .Where(x => x.Id == athleteProfileId)
            .Select(x => (Guid?)x.UserId)
            .SingleOrDefaultAsync(ct);

        return userId is { } id ? await PersonAsync(id, ct) : null;
    }

    /// <summary>The athlete and coach of a session, or null when either cannot be found.</summary>
    public async Task<(NotificationPerson Athlete, NotificationPerson Coach)?> SessionPartiesAsync(
        Session session, CancellationToken ct)
    {
        var athlete = await AthleteByProfileAsync(session.AthleteProfileId, ct);
        var coach = await PersonAsync(session.CoachId, ct);
        return athlete is null || coach is null ? null : (athlete, coach);
    }

    /// <summary>A name to show; an athlete who never finished Complete Profile has only an email.</summary>
    public static string DisplayName(string? fullName, string email) =>
        string.IsNullOrWhiteSpace(fullName) ? email : fullName.Trim();
}

/// <summary>The app paths notifications open. Kept in one place because they mirror the app's routes.</summary>
public static class NotificationLinks
{
    public static string AdminSession(Guid sessionId) => $"/admin/schedule/{sessionId}";
    public static string AthleteSession(Guid sessionId) => $"/athlete/sessions/{sessionId}";
    public static string AdminAthlete(Guid athleteUserId) => $"/admin/athletes/{athleteUserId}";
    public const string AdminPayments = "/admin/profile/payments";
    public const string AdminTodayResponses = "/admin/profile/today-responses";
    public const string AthleteHome = "/athlete";
    public const string AthleteBuy = "/athlete/buy";
    public const string AthleteBook = "/athlete/book";
    public const string AthleteToday = "/athlete/today";
    public const string AthletePoints = "/athlete/points";
    public static string AdminObservationRequest(Guid id) => $"/admin/profile/observation-requests/{id}";
    public static string AthleteObservationRequest(Guid id) => $"/athlete/observation-requests/{id}";
    public static string AdminConversation(Guid athleteUserId) => $"/admin/messages/{athleteUserId}";
    public static string AdminFollowUpRequest(Guid id) => $"/admin/profile/follow-up-requests/{id}";

    /// <summary>The parent app: its paths mirror the athlete's under /parent, for one child.</summary>
    public static string ParentHome(Guid athleteProfileId) => $"/parent?athlete={athleteProfileId}";

    public static string ParentFollowUpRequest(Guid athleteProfileId, Guid id) =>
        $"/parent/follow-up-requests/{id}?athlete={athleteProfileId}";

    /// <summary>
    /// An athlete's link as their parent opens it: "/athlete/sessions/x" is "/parent/sessions/x"
    /// for that child. Anything outside /athlete goes to the parent's Home for the child.
    /// </summary>
    public static string ForParent(string athleteLink, Guid athleteProfileId)
    {
        if (!athleteLink.StartsWith(AthleteHome, StringComparison.Ordinal)) return ParentHome(athleteProfileId);
        var rest = athleteLink[AthleteHome.Length..];
        var separator = rest.Contains('?') ? '&' : '?';
        return $"/parent{rest}{separator}athlete={athleteProfileId}";
    }
    public const string AthleteConversation = "/athlete/messages";

    public static string Session(NotificationPerson person, Guid sessionId) =>
        person.Role == UserRole.Admin ? AdminSession(sessionId) : AthleteSession(sessionId);
}

/// <summary>Wording shared by several notifications.</summary>
public static class NotificationText
{
    /// <summary>
    /// "today at 18:00", "tomorrow at 10:00", or "Tue 9 Dec at 10:00", in the reader's zone.
    /// 24-hour time, which is what the client's market reads.
    /// </summary>
    public static string When(DateTime startUtc, string timeZone, DateTime nowUtc)
    {
        var zone = Zone(timeZone);
        var start = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), zone);
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone).Date;
        var time = start.ToString("HH:mm", CultureInfo.InvariantCulture);

        if (start.Date == today) return $"today at {time}";
        if (start.Date == today.AddDays(1)) return $"tomorrow at {time}";
        return $"{start.ToString("ddd d MMM", CultureInfo.InvariantCulture)} at {time}";
    }

    public static string Kind(DeliveryType type) => type switch
    {
        DeliveryType.Online => "online session",
        DeliveryType.FaceToFace => "face-to-face session",
        DeliveryType.Observation => "observation",
        DeliveryType.FollowUpCall => "follow-up call",
        _ => "session"
    };

    /// <summary>"an online session", "a face-to-face session", "an observation".</summary>
    public static string WithArticle(string kind) =>
        ("aeiou".Contains(char.ToLowerInvariant(kind[0])) ? "an " : "a ") + kind;

    /// <summary>EGP from piastres, e.g. "EGP 1,500" or "EGP 1,500.50".</summary>
    public static string Money(long minor)
    {
        var pounds = minor / 100m;
        return "EGP " + pounds.ToString(minor % 100 == 0 ? "#,0" : "#,0.00", CultureInfo.InvariantCulture);
    }

    private static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }
}
