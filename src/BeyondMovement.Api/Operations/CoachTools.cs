using BeyondMovement.Api.Points;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Finance.Domain;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Operations;

/// <summary>Small one-off operator commands for the coach's account.</summary>
public static class CoachTools
{
    /// <summary>
    /// <c>set-opening-balance</c>: <c>OpeningBalance__CoachEmail</c> (an Admin) and
    /// <c>OpeningBalance__AmountEgp</c> (pounds, e.g. 21000). Sets what Finance's All Time total
    /// starts from. Running it again replaces the amount.
    /// </summary>
    public static async Task<int> SetOpeningBalanceAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var email = config["OpeningBalance:CoachEmail"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || !decimal.TryParse(config["OpeningBalance:AmountEgp"],
                System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var pounds))
        {
            Console.WriteLine("Refused: set OpeningBalance__CoachEmail and OpeningBalance__AmountEgp (e.g. 21000).");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var coach = await db.Users.AsNoTracking().Where(x => x.Email == email && x.Role == UserRole.Admin)
            .Select(x => new { x.CoachId }).SingleOrDefaultAsync(ct);
        if (coach is null)
        {
            Console.WriteLine($"Refused: no Admin account has the email {email}.");
            return 2;
        }

        var minor = (long)Math.Round(pounds * 100m, MidpointRounding.AwayFromZero);
        var now = DateTime.UtcNow;
        var row = await db.OpeningBalances.SingleOrDefaultAsync(x => x.CoachId == coach.CoachId, ct);
        var before = row?.AmountMinor;
        if (row is null) db.OpeningBalances.Add(OpeningBalance.Create(coach.CoachId, minor, now));
        else row.Set(minor, now);
        await db.SaveChangesAsync(ct);

        Console.WriteLine($"Opening balance: {(before is null ? "none" : $"{before / 100m:N2} EGP")} -> {minor / 100m:N2} EGP (All Time only).");
        logger.LogInformation("Opening balance set for coach {CoachId}", coach.CoachId);
        return 0;
    }

    /// <summary>
    /// <c>lookup-accounts</c>: <c>Lookup__Names</c> (comma-separated, e.g. "Ismet,Laila,Corine").
    /// Prints the full email of the accounts whose name contains one of them. Read-only; only
    /// the names asked for, so other people's emails stay out of the logs.
    /// </summary>
    public static async Task<int> LookupAccountsAsync(IServiceProvider services, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var names = (config["Lookup:Names"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length >= 3).Select(x => x.ToLowerInvariant()).ToList();
        if (names.Count == 0)
        {
            Console.WriteLine("Refused: set Lookup__Names (comma-separated, at least 3 letters each).");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var accounts = await db.Users.AsNoTracking()
            .Where(x => x.Role != UserRole.Admin && x.FullName != null)
            .Select(x => new { x.FullName, x.Email, x.Role, x.Status })
            .ToListAsync(ct);
        var found = accounts.Where(x => names.Any(n => x.FullName!.ToLowerInvariant().Contains(n))).OrderBy(x => x.FullName).ToList();
        Console.WriteLine("=== LOOKUP (read-only) ===");
        foreach (var x in found) Console.WriteLine($"FOUND   {x.Role,-8} {x.FullName,-28} {x.Email}  {x.Status}");
        Console.WriteLine($"Matches: {found.Count}");
        return 0;
    }

    /// <summary>
    /// <c>points-preview</c>: for every athlete, what the launch backfill would give: 50 for each
    /// session attended in the app and 1,500 for every 3rd paid package, beside their balance now.
    /// Imported history is shown for reference only; it never earns points. Read-only. Names only.
    /// </summary>
    public static async Task<int> PointsPreviewAsync(IServiceProvider services, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var rows = await (
            from user in db.Users.AsNoTracking()
            join profile in db.AthleteProfiles.AsNoTracking() on user.Id equals profile.UserId
            where user.Role == UserRole.Athlete && user.Status != UserStatus.Deleted
            select new
            {
                Name = user.FullName ?? "(no name yet)",
                Sessions = db.Sessions.Count(s => s.AthleteProfileId == profile.Id && s.Status == SessionStatus.Attended
                                                  && !s.Imported && s.DeliveryType != DeliveryType.FollowUpCall),
                Packages = db.PackagePurchases.Count(p => p.AthleteUserId == user.Id
                                                          && p.Status == PurchasePaymentStatus.Paid && p.PriceMinor > 0),
                Imported = db.PurchasedPackages.Count(p => p.AthleteProfileId == profile.Id && p.Imported),
                Balance = db.PointsEntries.Where(p => p.AthleteUserId == user.Id).Sum(p => (int?)p.Points) ?? 0
            })
            .ToListAsync(ct);

        static int Worth(int sessions, int packages) =>
            sessions * PointsRules.SessionAttended + packages / PointsRules.PackagesEvery * PointsRules.PackagesBonus;

        Console.WriteLine("=== POINTS PREVIEW (read-only: nothing is awarded) ===");
        Console.WriteLine($"POINTS  {"Athlete",-28} {"Sessions",8} {"Paid pkgs",9} {"= points",9} {"Imported pkgs (not counted)",28}  Balance now");
        foreach (var x in rows.OrderBy(x => x.Name))
            Console.WriteLine($"POINTS  {x.Name,-28} {x.Sessions,8} {x.Packages,9} {Worth(x.Sessions, x.Packages),9:N0} {x.Imported,28}  {x.Balance:N0}");
        Console.WriteLine($"POINTS  {"TOTAL",-28} {rows.Sum(x => x.Sessions),8} {rows.Sum(x => x.Packages),9} {rows.Sum(x => Worth(x.Sessions, x.Packages)),9:N0}");
        return 0;
    }

    /// <summary>
    /// <c>points-backfill(-dry-run)</c>: pays points for sessions attended and packages paid in the app
    /// since launch (see <see cref="PointsService.BackfillAsync"/>). The real run needs
    /// <c>Points__Confirm=BACKFILL-POINTS</c>. Names only, no emails.
    /// </summary>
    public static async Task<int> PointsBackfillAsync(IServiceProvider services, bool apply, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        if (apply && config["Points:Confirm"] != "BACKFILL-POINTS")
        {
            Console.WriteLine("Refused: set Points__Confirm=BACKFILL-POINTS for the real run.");
            return 2;
        }

        using var scope = services.CreateScope();
        if (apply && scope.ServiceProvider.GetRequiredService<PointsAccess>().PilotEmails() is not null)
        {
            Console.WriteLine("Refused: points are still on for trial athletes only. Remove Points__PilotEmails (the launch) first.");
            return 2;
        }

        var points = scope.ServiceProvider.GetRequiredService<PointsService>();
        var rows = await points.BackfillAsync(apply, ct);

        Console.WriteLine(apply ? "=== POINTS BACKFILL ===" : "=== POINTS BACKFILL: DRY RUN (nothing is changed) ===");
        foreach (var x in rows.OrderBy(x => x.Name))
            Console.WriteLine($"POINTS  {x.Name,-28} {x.Sessions,3} sessions {x.PaidPackages,3} paid packages  +{x.NewPoints:N0} points");
        Console.WriteLine($"POINTS  TOTAL {rows.Sum(x => x.Sessions)} sessions, {rows.Sum(x => x.PaidPackages)} paid packages, +{rows.Sum(x => x.NewPoints):N0} points for {rows.Count(x => x.NewPoints > 0)} athletes");
        Console.WriteLine(apply ? "Saved." : "Dry run only. Nothing was changed.");
        return 0;
    }
}
