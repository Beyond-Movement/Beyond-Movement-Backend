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
}
