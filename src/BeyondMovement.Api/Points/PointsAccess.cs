using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Points;

/// <summary>
/// Who has points. While <c>Points__PilotEmails</c> is set (comma-separated emails), only those
/// athletes do: they see the points screens (<c>enabled: true</c>), earn points, get the 9:00 call
/// and can be given points. Everyone else sees and earns nothing. Unset or empty means everyone,
/// which is the launch. Read on every use, so changing the setting needs no code change.
/// </summary>
public sealed class PointsAccess(AppDbContext db, IConfiguration config)
{
    public const string PilotEmailsKey = "Points:PilotEmails";

    /// <summary>The trial athletes' emails, or null when points are on for everyone.</summary>
    public IReadOnlyList<string>? PilotEmails()
    {
        var emails = (config[PilotEmailsKey] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant())
            .ToList();
        return emails.Count == 0 ? null : emails;
    }

    /// <summary>Narrows a list of users to those who have points (all of them after launch).</summary>
    public IQueryable<User> OnlyOn(IQueryable<User> users)
    {
        var pilot = PilotEmails();
        return pilot is null ? users : users.Where(x => pilot.Contains(x.Email));
    }

    public async Task<bool> IsOnAsync(Guid athleteUserId, CancellationToken ct) =>
        PilotEmails() is null || await OnlyOn(db.Users.AsNoTracking()).AnyAsync(x => x.Id == athleteUserId, ct);
}
