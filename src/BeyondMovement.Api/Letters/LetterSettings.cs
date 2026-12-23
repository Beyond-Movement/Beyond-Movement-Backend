using BeyondMovement.Api.Dashboard;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Letters;

/// <summary>
/// Who can write a letter, which year it is written to, and which clock it runs on. Read on every
/// use, so changing the task definition needs no code change.
/// <list type="bullet">
/// <item><c>Letters__PilotEmails</c> (comma-separated): only these athletes have the feature.</item>
/// <item><c>Letters__OpenToAll</c> = true: every athlete has it (the launch).</item>
/// <item>Neither: nobody has it. Unlike points, the safe default is off.</item>
/// <item><c>Letters__Year</c>: the year letters are written to (2027 unless set).</item>
/// <item><c>Letters__DemoHours</c>: when set, a letter sealed now opens this many hours later and
/// its countdown runs in hours rather than months, so the coach can watch the whole journey.</item>
/// <item><c>Letters__DemoMinutes</c>: the same in minutes (12 = one "month" a minute). Wins over
/// hours when both are set.</item>
/// </list>
/// </summary>
public sealed class LetterSettings(AppDbContext db, IConfiguration config)
{
    public const string PilotEmailsKey = "Letters:PilotEmails";
    public const string OpenToAllKey = "Letters:OpenToAll";
    public const string YearKey = "Letters:Year";
    public const string DemoHoursKey = "Letters:DemoHours";
    public const string DemoMinutesKey = "Letters:DemoMinutes";
    public const int DefaultYear = 2027;

    public int Year => int.TryParse(config[YearKey], out var year) && year > 2000 ? year : DefaultYear;

    /// <summary>How long a demo letter takes to open, or null when letters run on the calendar.</summary>
    public TimeSpan? DemoSpan =>
        int.TryParse(config[DemoMinutesKey], out var minutes) && minutes > 0 ? TimeSpan.FromMinutes(minutes)
        : int.TryParse(config[DemoHoursKey], out var hours) && hours > 0 ? TimeSpan.FromHours(hours)
        : null;

    public async Task<bool> IsOnAsync(Guid athleteUserId, CancellationToken ct)
    {
        if (bool.TryParse(config[OpenToAllKey], out var all) && all) return true;

        var pilot = (config[PilotEmailsKey] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant())
            .ToList();
        return pilot.Count > 0
            && await db.Users.AsNoTracking().AnyAsync(x => x.Id == athleteUserId && pilot.Contains(x.Email), ct);
    }
}

/// <summary>
/// The letter's dates, in the coach's time zone (Africa/Cairo), with the server's clock in charge.
/// </summary>
public static class LetterCalendar
{
    public const string TimeZone = "Africa/Cairo";
    public const int Months = 12;

    private static TimeZoneInfo Zone => DashboardPeriods.Resolve(TimeZone);

    private static DateTime CairoToUtc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Zone);

    /// <summary>Letters can be written and sealed until the end of the year's first quarter.</summary>
    public static DateTime WriteDeadlineUtc(int year) => CairoToUtc(new DateTime(year, 4, 1));

    /// <summary>A letter opens at the start of 31 December of its year.</summary>
    public static DateTime OpensAtUtc(int year) => CairoToUtc(new DateTime(year, 12, 31));

    /// <summary>
    /// How much of the logo is filled, 0 to 12: one step per calendar month of the letter's year
    /// (January is 1, December is 12, even though it opens on the 31st), or one step per twelfth of
    /// the demo clock. Every number the app shows is worked out from this one.
    /// </summary>
    public static int FilledMonths(Letter letter, DateTime nowUtc)
    {
        if (letter is not { IsSealed: true, SealedAtUtc: { } sealedAt, OpensAtUtc: { } opensAt }) return 0;
        if (letter.IsOpen(nowUtc)) return Months;

        if (letter.DemoClock)
        {
            var share = (nowUtc - sealedAt) / (opensAt - sealedAt);
            return Math.Clamp((int)Math.Floor(share * Months), 0, Months);
        }

        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), Zone);
        return local.Year < letter.Year ? 0 : local.Year > letter.Year ? Months : local.Month;
    }
}
