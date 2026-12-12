using System.Security.Cryptography;
using System.Text;
using BeyondMovement.Modules.Identity.Services;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// A short-lived signed link to one coach's report for one month.
/// <para>
/// Signed rather than authenticated because the browser opens it, not the app, and cannot send
/// the app's token — the same arrangement as the "Add to calendar" link. The signature covers the
/// coach, the month and the expiry; keyed from the JWT signing key with its own purpose label.
/// </para>
/// </summary>
public sealed class MonthlyReportLinks(IOptions<JwtOptions> jwt)
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(1);

    /// <param name="extension"><c>xlsx</c> for the spreadsheet, <c>html</c> for the web page.</param>
    public string LinkPath(Guid coachId, int year, int month, DateTime nowUtc, string extension = "xlsx")
    {
        var expires = new DateTimeOffset(nowUtc.Add(LinkLifetime)).ToUnixTimeSeconds();
        var key = MonthKey(year, month);
        return $"/api/v1/reports/monthly/{key}.{extension}?coach={coachId:D}&exp={expires}&sig={Sign(coachId, key, expires)}";
    }

    public bool IsValid(Guid coachId, string month, long expires, string? signature, DateTime nowUtc) =>
        signature is not null
        && expires > new DateTimeOffset(nowUtc).ToUnixTimeSeconds()
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Sign(coachId, month, expires)), Encoding.ASCII.GetBytes(signature));

    public static string MonthKey(int year, int month) => $"{year:D4}-{month:D2}";

    /// <summary>"2026-12" to (2026, 12); anything else is null.</summary>
    public static (int Year, int Month)? ParseMonth(string? value)
    {
        if (value is not { Length: 7 } || value[4] != '-') return null;
        if (!int.TryParse(value.AsSpan(0, 4), out var year) || !int.TryParse(value.AsSpan(5, 2), out var month))
            return null;
        return year is >= 2000 and <= 2100 && month is >= 1 and <= 12 ? (year, month) : null;
    }

    private string Sign(Guid coachId, string month, long expires)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwt.Value.SigningKey), "monthly-report-link"u8);
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{coachId:D}:{month}:{expires}"));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
