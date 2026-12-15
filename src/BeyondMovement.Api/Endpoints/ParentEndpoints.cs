using System.Security.Claims;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Api.Parents;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity;
using BeyondMovement.Modules.Identity.Features.Invitations;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

public sealed record AddParentRequest(string? Email);

/// <summary>One parent of an athlete, as the coach sees them on the athlete's profile.</summary>
/// <param name="ParentUserId">Set once they have an account; null while only invited.</param>
/// <param name="InvitationId">Set while invited and not yet registered.</param>
/// <param name="Status"><c>Linked</c> (has an account) or <c>Invited</c>.</param>
public sealed record ParentResponse(
    Guid? ParentUserId, Guid? InvitationId, string Email, string? FullName, string Status,
    DateTime? LinkedAtUtc, DateTime? InvitationExpiresAtUtc);

/// <summary>A child a parent may act for. <c>AthleteId</c> is what goes in the X-Athlete-Id header.</summary>
public sealed record ParentChildResponse(Guid AthleteId, Guid AthleteUserId, string FullName, bool BookingPaused);

public sealed record ParentProfileResponse(string Email, string? FullName, string? Phone, bool ProfileCompleted);

public sealed record UpdateParentProfileRequest(string? FullName, string? Phone);

public sealed class AddParentRequestValidator : AbstractValidator<AddParentRequest>
{
    public AddParentRequestValidator() =>
        RuleFor(x => x.Email).NotEmpty().MaximumLength(254).EmailAddress().WithMessage("Enter a valid email address.");
}

public sealed class UpdateParentProfileRequestValidator : AbstractValidator<UpdateParentProfileRequest>
{
    public UpdateParentProfileRequestValidator()
    {
        RuleFor(x => x.FullName).Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Enter your name.")
            .MaximumLength(200);
        // Optional for a parent; when given, the same rules as everyone's (PhonePolicy).
        RuleFor(x => x.Phone)
            .MaximumLength(PhonePolicy.MaximumInputLength)
            .Must(p => string.IsNullOrWhiteSpace(p) || PhonePolicy.TryNormalize(p, out _))
            .WithMessage(PhonePolicy.InvalidNumberMessage);
    }
}

/// <summary>
/// Parents: the coach adds and removes them on an athlete's profile; a parent lists the children
/// they act for and completes their own profile.
/// </summary>
public static class ParentEndpoints
{
    private const string ProblemJson = "application/problem+json";

    private static readonly Error AthleteNotFound =
        new(ApiErrorCodes.AthleteNotFound, "No such athlete.", StatusCodes.Status404NotFound);

    private static readonly Error ParentNotFound =
        new(ApiErrorCodes.ParentNotFound, "No such parent on this athlete.", StatusCodes.Status404NotFound);

    public static IEndpointRouteBuilder MapParentEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/athletes/{athleteId:guid}/parents")
            .WithTags("Parents")
            .RequireAuthorization("AdminOnly");

        admin.MapGet(string.Empty, List)
            .WithName("ListAthleteParents")
            .WithSummary("The athlete's parents: those with an account, then those still invited.")
            .WithDescription(
                "athleteId is the athlete's user id, as in every /athletes/{athleteId} route. Linked " +
                "parents (status Linked, with parentUserId) first, then pending invitations (status " +
                "Invited, with invitationId and invitationExpiresAtUtc). Unknown or another coach's " +
                "athlete is 404 ATHLETE_NOT_FOUND.")
            .Produces<IReadOnlyList<ParentResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        admin.MapPost(string.Empty, Add)
            .WithName("AddAthleteParent")
            .WithSummary("Add a parent to the athlete: invite them, or link an existing parent account.")
            .WithDescription(
                "{ email }. An address that already belongs to one of the coach's parents is linked " +
                "at once (status Linked; they are notified). Otherwise a parent invitation is emailed " +
                "(status Invited); adding the same address to the same athlete again sends a fresh " +
                "code. 409 EMAIL_NOT_A_PARENT when the address is an athlete's or the coach's, or has " +
                "a pending athlete invitation; 502 INVITATION_EMAIL_FAILED when the email could not " +
                "be sent. A parent may be added to several athletes, and an athlete may have several " +
                "parents.")
            .Produces<ParentResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status502BadGateway, ProblemJson);

        admin.MapDelete("/{parentUserId:guid}", Remove)
            .WithName("RemoveAthleteParent")
            .WithSummary("Unlink a parent from the athlete.")
            .WithDescription(
                "204. The parent loses access to this athlete at once; their account and any other " +
                "children stay. Not linked is 404 PARENT_NOT_FOUND.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        admin.MapDelete("/invitations/{invitationId:guid}", CancelInvitation)
            .WithName("CancelParentInvitation")
            .WithSummary("Cancel a parent invitation that has not been used.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        var parent = app.MapGroup("/api/v1/parent")
            .WithTags("Parents")
            .RequireAuthorization("ParentOnly")
            .ParentAllowed();

        parent.MapGet("/children", Children)
            .WithName("ListMyChildren")
            .WithSummary("The athletes this parent acts for.")
            .WithDescription(
                "Name order. Pass a child's athleteId in the X-Athlete-Id header to book, request " +
                "observations and follow-up calls, see sessions and packages, and pay for them. " +
                "bookingPaused: the coach has paused the child, so booking is refused. An empty " +
                "array when the coach has unlinked every child.")
            .Produces<IReadOnlyList<ParentChildResponse>>();

        parent.MapGet("/me", Profile)
            .WithName("GetParentProfile")
            .WithSummary("The parent's own profile.")
            .Produces<ParentProfileResponse>();

        parent.MapPut("/me", UpdateProfile)
            .WithName("UpdateParentProfile")
            .WithSummary("Set the parent's name and phone, completing their profile.")
            .WithDescription("fullName is required (max 200); phone is optional (blank clears it) and, when given, follows the same rules as everyone's.")
            .Produces<ParentProfileResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson);

        return app;
    }

    /// <summary>The athlete's profile id and name, when the athlete is this coach's.</summary>
    private static Task<AthleteRef?> AthleteAsync(AppDbContext db, Guid athleteUserId, Guid coachId, CancellationToken ct) =>
        (from profile in db.AthleteProfiles.AsNoTracking()
         join user in db.Users.AsNoTracking() on profile.UserId equals user.Id
         where user.Id == athleteUserId && user.Role == UserRole.Athlete && profile.CoachId == coachId
         select new AthleteRef(profile.Id, user.FullName ?? user.Email)).SingleOrDefaultAsync(ct);

    private sealed record AthleteRef(Guid ProfileId, string Name);

    private static async Task<IResult> List(
        Guid athleteId, AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        if (await AthleteAsync(db, athleteId, coachId, ct) is not { } athlete) return AthleteNotFound.ToProblem(http);
        return Results.Ok(await ParentsOfAsync(db, athlete.ProfileId, ct));
    }

    private static async Task<IReadOnlyList<ParentResponse>> ParentsOfAsync(AppDbContext db, Guid athleteProfileId, CancellationToken ct)
    {
        var linked = await (
            from link in db.ParentLinks.AsNoTracking()
            where link.AthleteProfileId == athleteProfileId
            join user in db.Users.AsNoTracking() on link.ParentUserId equals user.Id
            orderby link.CreatedAtUtc
            select new ParentResponse(user.Id, null, user.Email, user.FullName, "Linked", link.CreatedAtUtc, null))
            .ToListAsync(ct);

        var invited = await db.Invitations.AsNoTracking()
            .Where(x => x.AthleteProfileId == athleteProfileId && x.Role == UserRole.Parent
                && x.Status == InvitationStatus.Pending)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => new ParentResponse(null, x.Id, x.Email, null, "Invited", null, x.ExpiresAtUtc))
            .ToListAsync(ct);

        return [.. linked, .. invited.Where(x => linked.All(l => l.Email != x.Email))];
    }

    private static async Task<IResult> Add(
        Guid athleteId, AddParentRequest request, IValidator<AddParentRequest> validator,
        InviteParentHandler invite, AppDbContext db, NotificationPublisher publisher, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (!principal.TryGetIdentity(out var adminUserId, out var coachId)) return Results.Unauthorized();
        if (await AthleteAsync(db, athleteId, coachId, ct) is not { } athlete) return AthleteNotFound.ToProblem(http);

        var outcome = await invite.HandleAsync(adminUserId, coachId, request.Email!, athlete.ProfileId, athlete.Name, ct);
        if (outcome.IsFailure) return outcome.Error!.ToProblem(http);

        if (outcome.Value.ExistingParentUserId is { } parentUserId)
        {
            if (!await db.ParentLinks.AnyAsync(x => x.ParentUserId == parentUserId && x.AthleteProfileId == athlete.ProfileId, ct))
            {
                db.ParentLinks.Add(ParentLink.Create(coachId, parentUserId, athlete.ProfileId, clock.UtcNow));
                await db.SaveChangesAsync(ct);
                await publisher.PublishAsync(new NotificationDraft(parentUserId, NotificationType.ParentLinked,
                    "New child added", $"You can now book and pay for {athlete.Name}.",
                    NotificationLinks.ParentHome(athlete.ProfileId), athlete.ProfileId,
                    $"parent-linked:{athlete.ProfileId}:{parentUserId}"), CancellationToken.None);
            }
        }

        var row = (await ParentsOfAsync(db, athlete.ProfileId, ct))
            .First(x => string.Equals(x.Email, request.Email!.Trim(), StringComparison.OrdinalIgnoreCase));
        return Results.Created($"/api/v1/athletes/{athleteId}/parents", row);
    }

    private static async Task<IResult> Remove(
        Guid athleteId, Guid parentUserId, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        if (await AthleteAsync(db, athleteId, coachId, ct) is not { } athlete) return AthleteNotFound.ToProblem(http);

        var removed = await db.ParentLinks
            .Where(x => x.AthleteProfileId == athlete.ProfileId && x.ParentUserId == parentUserId)
            .ExecuteDeleteAsync(ct);
        return removed == 0 ? ParentNotFound.ToProblem(http) : Results.NoContent();
    }

    private static async Task<IResult> CancelInvitation(
        Guid athleteId, Guid invitationId, AppDbContext db, ManageInvitationsHandler invitations,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var adminUserId, out var coachId)) return Results.Unauthorized();
        if (await AthleteAsync(db, athleteId, coachId, ct) is not { } athlete) return AthleteNotFound.ToProblem(http);

        // Only this athlete's parent invitations, never an athlete's own through this route.
        if (!await db.Invitations.AnyAsync(x => x.Id == invitationId && x.AthleteProfileId == athlete.ProfileId
                && x.Role == UserRole.Parent, ct))
            return ParentNotFound.ToProblem(http);

        var revoked = await invitations.RevokeAsync(coachId, invitationId, adminUserId, ct);
        return revoked.IsFailure ? revoked.Error!.ToProblem(http) : Results.NoContent();
    }

    private static async Task<IResult> Children(AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetUserId(out var parentId)) return Results.Unauthorized();
        var children = await (
            from link in db.ParentLinks.AsNoTracking()
            where link.ParentUserId == parentId
            join profile in db.AthleteProfiles.AsNoTracking() on link.AthleteProfileId equals profile.Id
            join user in db.Users.AsNoTracking() on profile.UserId equals user.Id
            where user.Status != UserStatus.Deleted
            select new ParentChildResponse(profile.Id, user.Id, user.FullName ?? user.Email, user.Status == UserStatus.Paused))
            .ToListAsync(ct);
        return Results.Ok(children.OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static async Task<IResult> Profile(AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetUserId(out var parentId)) return Results.Unauthorized();
        var user = await db.Users.AsNoTracking().SingleAsync(x => x.Id == parentId, ct);
        return Results.Ok(new ParentProfileResponse(user.Email, user.FullName, user.Phone, user.ProfileCompleted));
    }

    private static async Task<IResult> UpdateProfile(
        UpdateParentProfileRequest request, IValidator<UpdateParentProfileRequest> validator, AppDbContext db,
        IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (!principal.TryGetUserId(out var parentId)) return Results.Unauthorized();

        var user = await db.Users.SingleAsync(x => x.Id == parentId, ct);
        var now = clock.UtcNow;
        user.SetFullName(request.FullName!.Trim(), now);
        user.SetPhone(string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(), now);
        if (!user.ProfileCompleted) user.MarkProfileCompleted(now);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new ParentProfileResponse(user.Email, user.FullName, user.Phone, user.ProfileCompleted));
    }
}
