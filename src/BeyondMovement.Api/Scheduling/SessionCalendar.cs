using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Api.Scheduling;

/// <summary>
/// "Add to calendar": a short-lived signed link to one session as an iCalendar (.ics) file.
/// <para>
/// Signed rather than authenticated because the phone's calendar app opens it, not the app, and
/// cannot send the app's token. The signature covers the session id and the expiry, so a link
/// opens that one session for a day and nothing else. Keyed from the JWT signing key with a
/// purpose label, so it never doubles as a token signature.
/// </para>
/// </summary>
public sealed class SessionCalendar(IOptions<JwtOptions> jwt)
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(1);

    public string LinkPath(Guid sessionId, DateTime nowUtc)
    {
        var expires = new DateTimeOffset(nowUtc.Add(LinkLifetime)).ToUnixTimeSeconds();
        return $"/api/v1/calendar/sessions/{sessionId:D}.ics?exp={expires}&sig={Sign(sessionId, expires)}";
    }

    public bool IsValid(Guid sessionId, long expires, string? signature, DateTime nowUtc) =>
        signature is not null
        && expires > new DateTimeOffset(nowUtc).ToUnixTimeSeconds()
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Sign(sessionId, expires)), Encoding.ASCII.GetBytes(signature));

    private string Sign(Guid sessionId, long expires)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwt.Value.SigningKey), "session-calendar-link"u8);
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{sessionId:D}:{expires}"));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>One event, RFC 5545. Times in UTC so every calendar shows them in its own zone.</summary>
    public static string Ics(Session session, string athleteName, DateTime nowUtc)
    {
        var what = session.DeliveryType == DeliveryType.Observation
            ? session.ObservationKind == ObservationKind.Online ? "Online observation" : "Match observation"
            : session.DeliveryType == DeliveryType.FaceToFace ? "Face-to-face session"
            : session.DeliveryType == DeliveryType.FollowUpCall ? "Follow-up call" : "Online session";

        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//Beyond Movement//Sessions//EN",
            "CALSCALE:GREGORIAN",
            "METHOD:PUBLISH",
            "BEGIN:VEVENT",
            $"UID:{session.Id:D}@beyondmovementbyn.com",
            $"DTSTAMP:{Utc(nowUtc)}",
            $"DTSTART:{Utc(session.ScheduledStartUtc)}",
            $"DTEND:{Utc(session.ScheduledEndUtc)}",
            $"SUMMARY:{Escape($"{what}: {athleteName}")}"
        };
        if (!string.IsNullOrWhiteSpace(session.LocationOrPlatform))
            lines.Add($"LOCATION:{Escape(session.LocationOrPlatform)}");
        if (!string.IsNullOrWhiteSpace(session.MeetingUrl))
            lines.Add($"URL:{session.MeetingUrl}");
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");

        return string.Join("\r\n", lines.Select(Fold)) + "\r\n";
    }

    private static string Utc(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string Escape(string value) => value
        .Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,")
        .Replace("\r\n", "\\n").Replace("\n", "\\n");

    // Lines longer than 75 octets are folded: CRLF then a space (RFC 5545 3.1).
    private static string Fold(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= 75) return line;
        var result = new StringBuilder();
        var count = 0;
        foreach (var ch in line)
        {
            var size = Encoding.UTF8.GetByteCount(ch.ToString());
            if (count + size > 74) { result.Append("\r\n "); count = 1; }
            result.Append(ch);
            count += size;
        }
        return result.ToString();
    }
}
