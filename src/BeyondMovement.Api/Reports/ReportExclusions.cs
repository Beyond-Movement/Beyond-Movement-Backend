using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Finance.Domain;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// Test accounts the coach's numbers leave out. While <c>Reports__ExcludedAthleteEmails</c> lists
/// athletes' emails (comma-separated), their payments, sessions, packages and observations are
/// left out of Finance, the dashboard's figures and the monthly report. Nothing else changes for
/// them: they still use the app, and the coach still sees them on her schedule and their profile.
/// Read on every use, so changing the setting needs no code change.
/// </summary>
public sealed class ReportExclusions(AppDbContext db, IConfiguration config)
{
    public const string EmailsKey = "Reports:ExcludedAthleteEmails";

    private List<string> Emails() =>
        [.. (config[EmailsKey] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant())];

    public IQueryable<PackagePurchase> Purchases(IQueryable<PackagePurchase> query)
    {
        var emails = Emails();
        return emails.Count == 0 ? query
            : query.Where(x => !db.Users.Any(u => u.Id == x.AthleteUserId && emails.Contains(u.Email)));
    }

    public IQueryable<Session> Sessions(IQueryable<Session> query)
    {
        var emails = Emails();
        return emails.Count == 0 ? query
            : query.Where(x => !db.AthleteProfiles.Any(p => p.Id == x.AthleteProfileId
                && db.Users.Any(u => u.Id == p.UserId && emails.Contains(u.Email))));
    }

    public IQueryable<PurchasedPackage> Packages(IQueryable<PurchasedPackage> query)
    {
        var emails = Emails();
        return emails.Count == 0 ? query
            : query.Where(x => !db.AthleteProfiles.Any(p => p.Id == x.AthleteProfileId
                && db.Users.Any(u => u.Id == p.UserId && emails.Contains(u.Email))));
    }

    public IQueryable<ObservationRequest> Observations(IQueryable<ObservationRequest> query)
    {
        var emails = Emails();
        return emails.Count == 0 ? query
            : query.Where(x => !db.AthleteProfiles.Any(p => p.Id == x.AthleteProfileId
                && db.Users.Any(u => u.Id == p.UserId && emails.Contains(u.Email))));
    }

    public IQueryable<AthleteProfile> Profiles(IQueryable<AthleteProfile> query)
    {
        var emails = Emails();
        return emails.Count == 0 ? query
            : query.Where(x => !db.Users.Any(u => u.Id == x.UserId && emails.Contains(u.Email)));
    }
}
