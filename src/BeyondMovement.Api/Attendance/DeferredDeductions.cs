using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Attendance;

/// <summary>
/// An athlete may book one session before their package is paid, and the coach may mark it. That
/// session is recorded owing one (<see cref="Session.DeductionPending"/>), and the athlete's next
/// package pays it here, as its first session — so the session they started with is part of the
/// package they bought, and is still deducted exactly once.
/// <para>
/// Called by both ways a package is born (Mark as Paid and the Admin's direct sale), on the
/// tracked new package, inside their transaction and before their save.
/// </para>
/// </summary>
public static class DeferredDeductions
{
    /// <returns>The sessions settled, for the audit line.</returns>
    public static async Task<IReadOnlyList<Guid>> SettleAsync(
        AppDbContext db, PurchasedPackage package, DateTime nowUtc, CancellationToken ct)
    {
        var owed = await db.Sessions
            .Where(x => x.AthleteProfileId == package.AthleteProfileId && x.DeductionPending)
            .OrderBy(x => x.ScheduledStartUtc)
            .ToListAsync(ct);

        var settled = new List<Guid>();
        foreach (var session in owed)
        {
            if (package.Consume(1, nowUtc).IsFailure) break;
            session.SettleDeferredDeduction(package.Id, package.UsedSessions, nowUtc);
            settled.Add(session.Id);
        }

        return settled;
    }
}
