using BeyondMovement.Api.Parents;
using System.Security.Claims;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

/// <param name="ExpiresAtUtc">When it comes down. Left out: 24 hours from now.</param>
public sealed record SaveAnnouncementRequest(string? Text, DateTime? ExpiresAtUtc = null);

public sealed record AnnouncementResponse(
    Guid Id, string Text, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, DateTime ExpiresAtUtc, bool IsLive);

/// <summary>What an athlete's Home shows.</summary>
public sealed record AthleteAnnouncementResponse(Guid Id, string Text, DateTime CreatedAtUtc, DateTime ExpiresAtUtc);

public sealed class SaveAnnouncementRequestValidator : AbstractValidator<SaveAnnouncementRequest>
{
    public SaveAnnouncementRequestValidator()
    {
        RuleFor(x => x.Text)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Write the announcement.")
            .MaximumLength(Announcement.MaxTextLength);
    }
}

/// <summary>
/// The coach's announcements: a message at the top of every athlete's Home, above "Beyond
/// Movement today", until it expires.
/// </summary>
public static class AnnouncementEndpoints
{
    private const string ProblemJson = "application/problem+json";

    /// <summary>How many past announcements the coach's list keeps.</summary>
    public const int HistoryLength = 30;

    private static readonly Error AnnouncementNotFound =
        new(ApiErrorCodes.AnnouncementNotFound, "No such announcement.", StatusCodes.Status404NotFound);

    public static IEndpointRouteBuilder MapAnnouncementEndpoints(this IEndpointRouteBuilder app)
    {
        var announcements = app.MapGroup("/api/v1/announcements")
            .WithTags("Announcements")
            .RequireAuthorization("AdminOnly");

        announcements.MapGet(string.Empty, List)
            .WithName("ListAnnouncements")
            .WithSummary("The coach's announcements: live ones first, then the most recent past ones.")
            .WithDescription(
                "Live (not yet expired) announcements newest first, then up to 30 expired ones, " +
                "most recently expired first. isLive tells them apart.")
            .Produces<IReadOnlyList<AnnouncementResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        announcements.MapPost(string.Empty, Create)
            .WithName("CreateAnnouncement")
            .WithSummary("Announce something to every athlete.")
            .WithDescription(
                "text is required, non-blank, trimmed, at most 500 characters. expiresAtUtc is " +
                "when it leaves the athletes' Home: in the future and at most 30 days away; left " +
                "out, 24 hours from now. Every active athlete also gets a notification.")
            .Produces<AnnouncementResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        announcements.MapPut("/{id:guid}", Edit)
            .WithName("UpdateAnnouncement")
            .WithSummary("Reword an announcement, or change when it comes down.")
            .WithDescription(
                "A full replacement, validated as POST; expiresAtUtc left out is 24 hours from " +
                "now. Athletes are not notified again. Another coach's, or an unknown id, is 404 " +
                "ANNOUNCEMENT_NOT_FOUND.")
            .Produces<AnnouncementResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        announcements.MapPost("/{id:guid}/end", End)
            .WithName("EndAnnouncement")
            .WithSummary("Take an announcement down now.")
            .WithDescription(
                "It leaves the athletes' Home at once and stays in the coach's list as expired. " +
                "Ending one already over changes nothing and is still 200.")
            .Produces<AnnouncementResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        announcements.MapDelete("/{id:guid}", Delete)
            .WithName("DeleteAnnouncement")
            .WithSummary("Remove an announcement for good.")
            .WithDescription("204 on success. An unknown id, or another coach's, is 404 ANNOUNCEMENT_NOT_FOUND.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        app.MapGet("/api/v1/me/announcements", Live)
            .ParentActsForAthlete()
            .WithTags("Announcements")
            .RequireAuthorization("AthleteOnly")
            .WithName("GetMyAnnouncements")
            .WithSummary("The coach's live announcements, newest first.")
            .WithDescription(
                "For the top of the athlete's Home. Only those not yet expired; an empty array " +
                "when there are none.")
            .Produces<IReadOnlyList<AthleteAnnouncementResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        return app;
    }

    private static AnnouncementResponse ToResponse(Announcement x, DateTime nowUtc) =>
        new(x.Id, x.Text, x.CreatedAtUtc, x.UpdatedAtUtc, x.ExpiresAtUtc, x.IsLive(nowUtc));

    /// <summary>The expiry asked for, or a validation problem.</summary>
    private static (DateTime? ExpiresAtUtc, IResult? Problem) Expiry(
        SaveAnnouncementRequest request, DateTime nowUtc, HttpContext http)
    {
        var expires = request.ExpiresAtUtc is { } asked
            ? (asked.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(asked, DateTimeKind.Utc) : asked.ToUniversalTime())
            : nowUtc.Add(Announcement.DefaultLifetime);

        string? message = expires <= nowUtc ? "Pick a time in the future."
            : expires > nowUtc.Add(Announcement.MaxLifetime) ? "An announcement can stay up for 30 days at most."
            : null;
        if (message is null) return (expires, null);

        var problem = new FluentValidation.Results.ValidationResult(
            [new FluentValidation.Results.ValidationFailure(nameof(SaveAnnouncementRequest.ExpiresAtUtc), message)]);
        return (null, problem.ToValidationProblem(http));
    }

    private static async Task<IResult> List(
        AppDbContext db, IClock clock, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        var now = clock.UtcNow;

        var mine = db.Announcements.AsNoTracking().Where(x => x.CoachId == coachId);
        var live = await mine.Where(x => x.ExpiresAtUtc > now)
            .OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var past = await mine.Where(x => x.ExpiresAtUtc <= now)
            .OrderByDescending(x => x.ExpiresAtUtc).ThenBy(x => x.Id)
            .Take(HistoryLength)
            .ToListAsync(ct);

        return Results.Ok(live.Concat(past).Select(x => ToResponse(x, now)).ToList());
    }

    private static async Task<IResult> Create(
        SaveAnnouncementRequest request, IValidator<SaveAnnouncementRequest> validator, AppDbContext db,
        AthleteBroadcasts broadcasts, IClock clock, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        var now = clock.UtcNow;
        var (expires, problem) = Expiry(request, now, http);
        if (problem is not null) return problem;

        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var announcement = Announcement.Post(coachId, request.Text!, expires!.Value, now);
        db.Announcements.Add(announcement);
        await db.SaveChangesAsync(ct);

        // Committed: a client that disconnects now must not cost the athletes their notification.
        await broadcasts.AnnouncedAsync(announcement, CancellationToken.None);

        return Results.Created($"/api/v1/announcements/{announcement.Id}", ToResponse(announcement, now));
    }

    private static async Task<IResult> Edit(
        Guid id, SaveAnnouncementRequest request, IValidator<SaveAnnouncementRequest> validator,
        AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        var now = clock.UtcNow;
        var (expires, problem) = Expiry(request, now, http);
        if (problem is not null) return problem;

        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var announcement = await db.Announcements.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (announcement is null) return AnnouncementNotFound.ToProblem(http);

        announcement.Revise(request.Text!, expires!.Value, now);
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToResponse(announcement, now));
    }

    private static async Task<IResult> End(
        Guid id, AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var announcement = await db.Announcements.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (announcement is null) return AnnouncementNotFound.ToProblem(http);

        var now = clock.UtcNow;
        announcement.End(now);
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToResponse(announcement, now));
    }

    private static async Task<IResult> Delete(
        Guid id, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var deleted = await db.Announcements
            .Where(x => x.Id == id && x.CoachId == coachId)
            .ExecuteDeleteAsync(ct);

        return deleted == 0 ? AnnouncementNotFound.ToProblem(http) : Results.NoContent();
    }

    private static async Task<IResult> Live(
        AppDbContext db, IClock clock, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        var now = clock.UtcNow;

        var live = await db.Announcements.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.ExpiresAtUtc > now)
            .OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new AthleteAnnouncementResponse(x.Id, x.Text, x.CreatedAtUtc, x.ExpiresAtUtc))
            .ToListAsync(ct);

        return Results.Ok(live);
    }
}
