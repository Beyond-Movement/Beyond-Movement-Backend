using BeyondMovement.Api.Packages;
using BeyondMovement.Api.Points;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Packages.Contracts;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling;
using BeyondMovement.Modules.Scheduling.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Attendance;

/// <summary>
/// Marking a session attended, and the package deduction that goes with it — architecture
/// section 6.7. It writes to both Scheduling and Packages, so by CLAUDE.md section 4 it belongs
/// here in the composition root rather than in either module.
/// <para>
/// <b>Exactly-once</b> is the single most important invariant in the product, and it is held by
/// three independent things rather than by this method being careful:
/// </para>
/// <list type="number">
/// <item><see cref="Session.Resolve"/> refuses any session that is not Scheduled, so a second
/// request never reaches the package at all.</item>
/// <item>Both rows carry an <c>xmin</c> row version. If two requests get past the status check at
/// the same instant, one <c>UPDATE</c> matches no row and EF raises a concurrency exception,
/// which becomes CONCURRENCY_CONFLICT. The loser deducts nothing.</item>
/// <item>A check constraint refuses <c>UsedSessions &gt; TotalSessions</c> whatever the
/// application believes.</item>
/// </list>
/// <para>
/// The architecture's sequence diagram writes this with <c>SELECT … FOR UPDATE</c>. The row
/// versions give the same guarantee — the second writer is rejected rather than made to wait —
/// without hand-written SQL for every read, and they are already how <see cref="Session"/> is
/// configured. The difference the caller sees is a 409 instead of a short block, which for a
/// double-tapped button is the better answer anyway.
/// </para>
/// </summary>
public sealed class AttendanceService(
    AppDbContext db, IClock clock, IAuditLogger audit, PurchasedPackageFeatureReader features,
    PointsService points, PointsNotifications pointsNotifications)
{
    public async Task<Result<AttendanceResponse>> ResolveAsync(
        Guid coachId, Guid actorUserId, Guid sessionId, AttendanceOutcome outcome,
        bool? deductSession, CancellationToken ct)
    {
        var session = await db.Sessions.FirstOrDefaultAsync(x => x.Id == sessionId && x.CoachId == coachId, ct);

        if (session is null)
            return Result<AttendanceResponse>.Failure(SchedulingErrors.SessionNotFound);

        var athleteName = await AthleteNameAsync(session.AthleteProfileId, ct);

        if (athleteName is null)
            return Result<AttendanceResponse>.Failure(SchedulingErrors.SessionNotFound);

        // Resolve rejects these states too, but this guard must run before package lookup. If the
        // first request consumed the package's final session, a retry still reports that the
        // session was already resolved rather than incorrectly claiming there is no package.
        var alreadyResolved = session.Status switch
        {
            SessionStatus.Attended => SchedulingErrors.SessionAlreadyAttended,
            SessionStatus.NoShow => SchedulingErrors.SessionAlreadyResolved,
            SessionStatus.Cancelled => SchedulingErrors.SessionCancelled,
            _ => null
        };

        if (alreadyResolved is not null)
            return Result<AttendanceResponse>.Failure(alreadyResolved);

        var nowUtc = clock.UtcNow;

        // ScheduledStartUtc is already the canonical UTC instant received from Calendly (or the
        // explicitly UTC observation input). Comparing UTC instants avoids applying the Admin's
        // display time zone a second time and changing the actual boundary.
        if (nowUtc < session.ScheduledStartUtc)
            return Result<AttendanceResponse>.Failure(SchedulingErrors.SessionNotStarted);

        var sessionOutcome = outcome switch
        {
            AttendanceOutcome.Attended => SessionStatus.Attended,
            AttendanceOutcome.NoShow => SessionStatus.NoShow,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown attendance outcome.")
        };

        // Attended defers to the session: one for an ordinary session (BR-05), and for an
        // observation the choice the Admin recorded when creating it (BR-07). A no-show is the
        // coach's explicit decision for this one session; endpoint validation guarantees it is
        // present. Two different deductSession fields, deliberately: one decided then, one now.
        // Both go through the session's own rule, so a follow-up call, which is free, takes
        // nothing even if the coach is asked about a no-show and says to deduct.
        var consumed = outcome == AttendanceOutcome.NoShow
            ? session.ConsumptionFor(SessionStatus.NoShow, noShowDeducts: deductSession == true)
            : session.ConsumptionFor(SessionStatus.Attended, noShowDeducts: false);

        // The package is only fetched when something is actually going to be taken off it. A
        // non-deducting observation and a non-deducting no-show are recorded for an athlete who has no
        // package at all, which is a real situation and not an error.
        PurchasedPackage? package = null;
        var deferred = false;

        if (consumed > 0)
        {
            package = await db.PurchasedPackages.FirstOrDefaultAsync(x =>
                x.AthleteProfileId == session.AthleteProfileId
                && x.Status == PurchasedPackageStatus.Active, ct);

            if (package is null)
            {
                // The one session an athlete may book before paying can be marked too: it is
                // recorded now and taken from their next package (DeferredDeductions). A second
                // one still needs a package, exactly as a second booking does.
                if (await db.Sessions.AnyAsync(x =>
                        x.AthleteProfileId == session.AthleteProfileId && x.DeductionPending, ct))
                    return Result<AttendanceResponse>.Failure(AttendanceErrors.ActivePackageNotFound);

                deferred = true;
                consumed = 0;
            }
        }

        // One transaction over both writes. Either the session records that it consumed a
        // session and the package records that it lost one, or neither happened — a session
        // marked attended against a balance that never moved is the failure this prevents.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var resolved = session.Resolve(sessionOutcome, consumed, actorUserId, nowUtc);

        if (resolved.IsFailure)
            return Result<AttendanceResponse>.Failure(resolved.Error!);

        if (deferred)
            session.DeferDeduction();

        if (package is not null)
        {
            var deduction = package.Consume(consumed, nowUtc);

            if (deduction.IsFailure)
                return Result<AttendanceResponse>.Failure(deduction.Error!);

            session.AttachToPackage(package.Id, package.UsedSessions);
        }
        else if (session.DeliveryType == DeliveryType.Observation && sessionOutcome == SessionStatus.Attended)
        {
            // An observation that deducted nothing still belongs on the package's report.
            var active = await db.PurchasedPackages.AsNoTracking()
                .Where(x => x.AthleteProfileId == session.AthleteProfileId && x.Status == PurchasedPackageStatus.Active)
                .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            if (active is { } activeId) session.RecordAgainstPackage(activeId);
        }


        var earned = new List<PointsEntry>();
        try
        {
            // 50 points for attending, committed with the attendance itself.
            if (sessionOutcome == SessionStatus.Attended
                && await points.SessionAttendedAsync(session, ct) is { } attendedPoints)
                earned.Add(attendedPoints);

            await db.SaveChangesAsync(ct);

            // A package this used up may complete the athlete's 3rd, 6th … finished package.
            if (package?.Status == PurchasedPackageStatus.Completed
                && await points.PackageEndedAsync(package, ct) is { } bonus)
                earned.Add(bonus);

            // Consumed value moving is exactly what the audit log exists for. Inside the
            // transaction, so a rolled-back deduction cannot leave behind a log entry claiming
            // it happened.
            await audit.WriteAsync($"Session{sessionOutcome}", actorUserId,
                $"session={session.Id} athleteProfile={session.AthleteProfileId} consumed={consumed}" +
                (deferred ? " deductionPending=true" : string.Empty) +
                (package is null ? string.Empty : $" package={package.Id} remaining={package.RemainingSessions}"), ct);

            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(ct);
            return Result<AttendanceResponse>.Failure(AttendanceErrors.ConcurrencyConflict);
        }
        catch (DbUpdateException exception) when (exception.InnerException?.Message.Contains(
            "UX_Sessions_OneDeductionPendingPerAthlete", StringComparison.Ordinal) == true)
        {
            // Two of the athlete's sessions marked at the same instant with no package: one wins.
            await transaction.RollbackAsync(ct);
            return Result<AttendanceResponse>.Failure(AttendanceErrors.ActivePackageNotFound);
        }

        if (earned.Count > 0) await pointsNotifications.EarnedAsync(earned, ct);


        return Result<AttendanceResponse>.Success(new AttendanceResponse(
            session.ToResponse(athleteName),
            consumed,
            package is null ? null : package.ToResponse(await features.ForAsync(package.Id, ct)),
            package is null ? null : await ProgressAsync(session, package, ct)));
    }

    /// <summary>
    /// Where a session sits in its package. Returns null when the session belongs to no package,
    /// which is the normal state for an athlete between packages.
    /// </summary>
    public async Task<SessionPackageProgress?> ProgressAsync(
        Session session, PurchasedPackage? package, CancellationToken ct)
    {
        // A resolved session names the package it consumed from; an unresolved one has to ask
        // which package is active now, since that is the one it would consume from.
        package ??= session.PackageId is { } packageId
            ? await db.PurchasedPackages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == packageId, ct)
            : await db.PurchasedPackages.AsNoTracking().FirstOrDefaultAsync(x =>
                x.AthleteProfileId == session.AthleteProfileId
                && x.Status == PurchasedPackageStatus.Active, ct);

        if (package is null)
            return null;

        int? number;

        if (session.ConsumedSessionCount > 0 && session.PackageId == package.Id)
        {
            // The package's used count immediately after the deduction is persisted on the
            // session. This works for both Attended and NoShow and remains historically stable.
            number = session.ConsumedPackagePosition;
        }
        else
        {
            // Not resolved yet, or resolved without consuming. Only the first has a position to
            // predict; a non-deducting observation never takes one, and saying "Session 7 of 12" about
            // it would be wrong in a way nobody would catch.
            // A follow-up call never takes one either, so it is never "Session 1 out of 4".
            number = session.Status == SessionStatus.Scheduled && package.RemainingSessions > 0
                && session.ConsumptionFor(SessionStatus.Attended, noShowDeducts: false) > 0
                ? package.UsedSessions + 1
                : null;
        }

        return new SessionPackageProgress(package.Id, package.Name, number,
            package.TotalSessions, package.UsedSessions, package.RemainingSessions);
    }

    /// <summary>
    /// The same join <c>SchedulingEndpoints</c> makes, for the same reason: sessions cannot see
    /// users, so the athlete's display name is composed here.
    /// </summary>
    private Task<string?> AthleteNameAsync(Guid athleteProfileId, CancellationToken ct) =>
        (from profile in db.AthleteProfiles
         join user in db.Users on profile.UserId equals user.Id
         where profile.Id == athleteProfileId
         select user.FullName ?? user.Email).SingleOrDefaultAsync(ct);
}
