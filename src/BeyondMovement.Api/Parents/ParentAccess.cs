using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Services;
using Microsoft.AspNetCore.Authorization;
using BeyondMovement.Api.Endpoints;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Parents;

/// <summary>Marks an endpoint a parent may call <b>as one of their children</b>.</summary>
public sealed class ParentActsForAthlete;

/// <summary>Marks an endpoint a parent may call <b>as themselves</b> (their notifications, their children).</summary>
public sealed class ParentOwnAccess;

public static class ParentAccessConventions
{
    /// <summary>
    /// A parent may call this for a linked child, naming the child's athlete profile in the
    /// <see cref="ParentAccessMiddleware.AthleteHeader"/> header. The endpoint then runs exactly as
    /// it would for that athlete, so every athlete rule (their data only, the 24-hour window, a
    /// paused account) applies unchanged.
    /// </summary>
    public static TBuilder ParentActsForAthlete<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ParentActsForAthlete());

    /// <summary>A parent may call this as themselves.</summary>
    public static TBuilder ParentAllowed<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ParentOwnAccess());

    /// <summary>The parent acting for this request, when a parent is acting for their child.</summary>
    public static Guid? ActingParentId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ParentAccessMiddleware.ActingParentClaim), out var id) ? id : null;

    public static bool IsParent(this ClaimsPrincipal principal) => principal.IsInRole(nameof(UserRole.Parent));
}

/// <summary>
/// The one gate between a parent and the API. <b>Deny by default:</b> a parent reaches an endpoint
/// only if it is marked <see cref="ParentOwnAccess"/> (as themselves) or
/// <see cref="ParentActsForAthlete"/> (as a child), or is anonymous. Everything else, and so the
/// athlete's tasks, chat and profile and every coach endpoint, answers 403 PARENT_NOT_ALLOWED
/// without the endpoint running.
/// <para>
/// Acting for a child: the request names the child's athlete profile in
/// <see cref="AthleteHeader"/>; a parent linked to that child has the request carried on as the
/// child (role Athlete, their user id and coach), with <see cref="ActingParentClaim"/> recording
/// who really acted. No header is 400 ATHLETE_REQUIRED; a child they are not linked to is 404
/// ATHLETE_NOT_FOUND, the same as one that does not exist.
/// </para>
/// <para>
/// Runs after authentication and before authorization, so the endpoint's own policy (such as
/// AthleteOnly) is checked against the child.
/// </para>
/// </summary>
public sealed class ParentAccessMiddleware(RequestDelegate next)
{
    public const string AthleteHeader = "X-Athlete-Id";
    public const string ActingParentClaim = "actingParentId";

    public async Task InvokeAsync(HttpContext context, AppDbContext db)
    {
        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true || !principal.IsParent())
        {
            await next(context);
            return;
        }

        var endpoint = context.GetEndpoint();
        var metadata = endpoint?.Metadata;
        if (metadata is null
            || metadata.GetMetadata<IAllowAnonymous>() is not null
            || metadata.GetMetadata<ParentOwnAccess>() is not null)
        {
            await next(context);
            return;
        }

        if (metadata.GetMetadata<ParentActsForAthlete>() is null)
        {
            await Deny(context, ApiErrorCodes.ParentNotAllowed, "This is not available to a parent account.", StatusCodes.Status403Forbidden);
            return;
        }

        if (!Guid.TryParse(principal.FindFirstValue(JwtRegisteredClaimNames.Sub), out var parentId))
        {
            await Deny(context, ApiErrorCodes.InvalidToken, "The token has no usable subject.", StatusCodes.Status401Unauthorized);
            return;
        }

        if (!Guid.TryParse(context.Request.Headers[AthleteHeader].ToString(), out var athleteProfileId))
        {
            await Deny(context, ApiErrorCodes.AthleteRequired, $"Say which child this is for, in the {AthleteHeader} header.",
                StatusCodes.Status400BadRequest);
            return;
        }

        var child = await (
            from link in db.ParentLinks.AsNoTracking()
            where link.ParentUserId == parentId && link.AthleteProfileId == athleteProfileId
            join profile in db.AthleteProfiles.AsNoTracking() on link.AthleteProfileId equals profile.Id
            join athlete in db.Users.AsNoTracking() on profile.UserId equals athlete.Id
            join parent in db.Users.AsNoTracking() on link.ParentUserId equals parent.Id
            where parent.Status == UserStatus.Active && parent.CoachId == athlete.CoachId
            select new { athlete.Id, athlete.CoachId }).SingleOrDefaultAsync(context.RequestAborted);

        if (child is null)
        {
            await Deny(context, ApiErrorCodes.AthleteNotFound, "No such child on this account.", StatusCodes.Status404NotFound);
            return;
        }

        var original = (ClaimsIdentity)principal.Identity;
        var identity = new ClaimsIdentity(
            original.Claims.Where(c => c.Type is not (JwtRegisteredClaimNames.Sub or TokenService.RoleClaim or TokenService.CoachIdClaim)),
            original.AuthenticationType, original.NameClaimType, original.RoleClaimType);
        identity.AddClaim(new Claim(JwtRegisteredClaimNames.Sub, child.Id.ToString()));
        identity.AddClaim(new Claim(TokenService.RoleClaim, nameof(UserRole.Athlete)));
        identity.AddClaim(new Claim(TokenService.CoachIdClaim, child.CoachId.ToString()));
        identity.AddClaim(new Claim(ActingParentClaim, parentId.ToString()));
        context.User = new ClaimsPrincipal(identity);

        await next(context);
    }

    // The same envelope as every other error, so the app has one shape to parse.
    private static Task Deny(HttpContext context, string code, string message, int status) =>
        new Error(code, message, status).ToProblem(context).ExecuteAsync(context);
}
