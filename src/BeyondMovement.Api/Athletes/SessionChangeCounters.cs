using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Athletes;

/// <summary>How often an athlete changed sessions themselves, for the coach.</summary>
/// <param name="Total">Every change the athlete made, all time.</param>
/// <param name="ThisPackage">Since their latest package began; 0 when they have never had one.</param>
/// <param name="Late">Of the total, made within 24 hours of the session.</param>
/// <param name="OutsideApp">Of the total, made through Calendly's own links rather than the app.</param>
public sealed record SessionChangeCount(int Total, int ThisPackage, int Late, int OutsideApp);

/// <param name="PackageStartedAtUtc">When the package "this package" counts from, or null.</param>
public sealed record SessionChangeCountersResponse(
    SessionChangeCount Cancellations,
    SessionChangeCount Reschedules,
    DateTime? PackageStartedAtUtc);

/// <summary>
/// Counts an athlete's own cancellations and reschedules from the scheduling history. Computed,
/// never stored, so it cannot drift from what happened. Changes the coach made are not counted,
/// and neither are those whose author could not be known (a missed webhook, or anything recorded
/// before authorship was tracked).
/// </summary>
public sealed class SessionChangeCounters(AppDbContext db)
{
    public async Task<SessionChangeCountersResponse?> ForAthleteAsync(Guid coachId, Guid athleteUserId, CancellationToken ct)
    {
        var profileId = await db.AthleteProfiles.AsNoTracking()
            .Where(x => x.UserId == athleteUserId && x.CoachId == coachId)
            .Select(x => (Guid?)x.Id)
            .SingleOrDefaultAsync(ct);
        if (profileId is null) return null;

        var packageStart = await db.PurchasedPackages.AsNoTracking()
            .Where(x => x.AthleteProfileId == profileId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .Select(x => (DateTime?)x.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

        var changes = await (
            from change in db.SchedulingChanges.AsNoTracking()
            join session in db.Sessions.AsNoTracking() on change.SessionId equals session.Id
            where session.AthleteProfileId == profileId
                  && change.ChangedBy == SchedulingActor.Athlete
                  && (change.Type == SchedulingChangeType.Cancelled || change.Type == SchedulingChangeType.Rescheduled)
            select new { change.Type, change.OccurredAtUtc, change.Late, change.ViaApp }).ToListAsync(ct);

        SessionChangeCount Count(SchedulingChangeType type)
        {
            var mine = changes.Where(x => x.Type == type).ToList();
            return new SessionChangeCount(
                mine.Count,
                packageStart is { } start ? mine.Count(x => x.OccurredAtUtc >= start) : 0,
                mine.Count(x => x.Late),
                mine.Count(x => !x.ViaApp));
        }

        return new SessionChangeCountersResponse(
            Count(SchedulingChangeType.Cancelled), Count(SchedulingChangeType.Rescheduled), packageStart);
    }
}
