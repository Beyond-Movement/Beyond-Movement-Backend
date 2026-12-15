using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Persistence;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Modules.Identity.Features.Invitations;

/// <summary>What adding a parent did: invited a new one, or found one who already has an account.</summary>
/// <param name="Invitation">The invitation emailed, when the address has no account yet.</param>
/// <param name="ExistingParentUserId">The parent's account, when they already have one: link it, no code needed.</param>
public sealed record ParentInvitationOutcome(InvitationResponse? Invitation, Guid? ExistingParentUserId);

/// <summary>
/// The coach adds a parent to an athlete. An address that already belongs to a parent (of another
/// child, say) is linked straight away; one that belongs to an athlete or the coach cannot become
/// a parent; anything else gets a parent invitation by email. Re-adding the same address to the
/// same child replaces the pending code, as with athletes.
/// </summary>
public sealed class InviteParentHandler(
    IIdentityDbContext db,
    ITokenService tokens,
    IEmailSender email,
    IAuditLogger audit,
    IClock clock,
    IOptions<EmailBrandingOptions> branding,
    ILogger<InviteParentHandler> logger)
{
    public async Task<Result<ParentInvitationOutcome>> HandleAsync(
        Guid adminUserId, Guid coachId, string emailAddress, Guid athleteProfileId, string childName,
        CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var address = emailAddress.Trim().ToLowerInvariant();

        var existingUser = await db.Users.AsNoTracking()
            .Where(u => u.Email == address && u.Status != UserStatus.Deleted)
            .Select(u => new { u.Id, u.Role, u.CoachId })
            .FirstOrDefaultAsync(ct);
        if (existingUser is not null)
        {
            return existingUser.Role == UserRole.Parent && existingUser.CoachId == coachId
                ? Result<ParentInvitationOutcome>.Success(new ParentInvitationOutcome(null, existingUser.Id))
                : Result<ParentInvitationOutcome>.Failure(new Error(ApiErrorCodes.EmailNotAParent,
                    "This email already has an athlete or coach account, so it cannot be a parent's.", 409));
        }

        // Invited as an athlete and not yet registered: it cannot be a parent's as well.
        if (await db.Invitations.AnyAsync(i => i.Email == address && i.Status == InvitationStatus.Pending
                && i.Role == UserRole.Athlete, ct))
            return Result<ParentInvitationOutcome>.Failure(new Error(ApiErrorCodes.EmailNotAParent,
                "This email has a pending athlete invitation, so it cannot be a parent's.", 409));

        var rawCode = InvitationCode.Generate();
        var codeHash = tokens.Hash(InvitationCode.Normalize(rawCode));

        var existing = await db.Invitations.FirstOrDefaultAsync(i => i.Email == address
            && i.Status == InvitationStatus.Pending && i.Role == UserRole.Parent && i.AthleteProfileId == athleteProfileId, ct);
        Invitation invitation;
        if (existing is not null)
        {
            existing.ReplaceCode(codeHash, now);
            invitation = existing;
        }
        else
        {
            invitation = Invitation.CreateForParent(address, codeHash, coachId, adminUserId, athleteProfileId, now);
            db.Invitations.Add(invitation);
        }

        await db.SaveChangesAsync(ct);

        try
        {
            await email.SendAsync(
                EmailTemplates.Invitation(address, rawCode, invitation.ExpiresAtUtc,
                    branding: branding.Value.ToBranding(), parentOf: childName), ct);
        }
        catch (EmailDeliveryException ex)
        {
            logger.LogError(ex, "Parent invitation {InvitationId} saved but its email could not be sent", invitation.Id);
            return Result<ParentInvitationOutcome>.Failure(IdentityErrors.InvitationEmailFailed);
        }

        await audit.WriteAsync("ParentInvitationSent", adminUserId, $"Parent invitation {invitation.Id} issued.", ct);
        logger.LogInformation("Parent invitation {InvitationId} created", invitation.Id);

        return Result<ParentInvitationOutcome>.Success(new ParentInvitationOutcome(invitation.ToResponse(), null));
    }
}
