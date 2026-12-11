using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Persistence;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BeyondMovement.Modules.Identity.Features.AccountStatus;

/// <summary>
/// Pausing and reactivating an athlete account (BR-10).
/// <para>
/// Lives in Identity rather than Athletes because it changes <c>Users.Status</c>, an identity
/// concern. A paused athlete stays signed in; the pipeline closes booking to them. The
/// athlete's profile is untouched.
/// </para>
/// </summary>
public sealed class SetAccountStatusHandler(
    IIdentityDbContext db,
    IClock clock,
    IAuditLogger audit,
    ILogger<SetAccountStatusHandler> logger)
{
    public async Task<Result<UserStatus>> PauseAsync(
        Guid coachId, Guid athleteUserId, Guid actorUserId, CancellationToken ct = default)
    {
        // Before reading anything: a refresh in progress commits first, so its replacement is
        // among the tokens revoked below, and the two cannot deadlock (UserSessionLock).
        await using var transaction = await db.BeginUserSessionLockAsync(athleteUserId, ct);

        var now = clock.UtcNow;
        var user = await FindAthleteAsync(coachId, athleteUserId, ct);

        if (user is null)
            return Result<UserStatus>.Failure(IdentityErrors.AthleteNotFound);

        if (user.Status == UserStatus.Paused)
            return Result<UserStatus>.Success(user.Status);   // idempotent: already where the caller wants it

        user.Pause(now);

        // The athlete stays signed in: a paused account keeps the app and loses only booking,
        // which the per-request check in the pipeline closes. Their sessions are not revoked.
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        await audit.WriteAsync("AthletePaused", actorUserId, $"Athlete {user.Id} paused.", ct);

        logger.LogInformation("Athlete {UserId} paused", user.Id);

        return Result<UserStatus>.Success(user.Status);
    }

    public async Task<Result<UserStatus>> ReactivateAsync(
        Guid coachId, Guid athleteUserId, Guid actorUserId, CancellationToken ct = default)
    {
        // Revokes nothing, but changes the status a refresh decides on - so it takes the same
        // lock, and a refresh reads the status either before or after it, never half-way.
        await using var transaction = await db.BeginUserSessionLockAsync(athleteUserId, ct);

        var now = clock.UtcNow;
        var user = await FindAthleteAsync(coachId, athleteUserId, ct);

        if (user is null)
            return Result<UserStatus>.Failure(IdentityErrors.AthleteNotFound);

        if (user.Status == UserStatus.Active)
            return Result<UserStatus>.Success(user.Status);

        user.Reactivate(now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        await audit.WriteAsync("AthleteReactivated", actorUserId, $"Athlete {user.Id} reactivated.", ct);

        // Deliberately issues nothing: the athlete signs in again themselves.
        logger.LogInformation("Athlete {UserId} reactivated", user.Id);

        return Result<UserStatus>.Success(user.Status);
    }

    /// <summary>
    /// Scoped to the coach and to the Athlete role. Another coach's athlete, an unknown id, or
    /// the Admin's own record are all "not found" rather than "forbidden" — a 403 would confirm
    /// the row exists (CLAUDE.md section 6).
    /// </summary>
    private Task<User?> FindAthleteAsync(Guid coachId, Guid athleteUserId, CancellationToken ct) =>
        db.Users.FirstOrDefaultAsync(
            u => u.Id == athleteUserId
                 && u.CoachId == coachId
                 && u.Role == UserRole.Athlete
                 && u.Status != UserStatus.Deleted,
            ct);
}
