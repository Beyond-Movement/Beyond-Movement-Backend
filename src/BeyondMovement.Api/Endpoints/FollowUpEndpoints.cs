using System.Security.Claims;
using BeyondMovement.Api.Dashboard;
using BeyondMovement.Api.Notifications;
using BeyondMovement.Api.Parents;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Scheduling.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

/// <param name="RequestedStartUtc">From tomorrow on, in the coach's calendar: never the same day.</param>
public sealed record CreateFollowUpRequest(DateTime? RequestedStartUtc, string? Note);

/// <param name="StartUtc">A different time than the parent asked for; left out, theirs is kept.</param>
public sealed record AcceptFollowUpRequest(DateTime? StartUtc);

public sealed record FollowUpRequestResponse(
    Guid Id, Guid AthleteId, string AthleteName, Guid ParentUserId, string ParentName,
    DateTime RequestedStartUtc, int DurationMinutes, string? Note, FollowUpRequestStatus Status,
    Guid? SessionId, DateTime CreatedAtUtc, DateTime? ResolvedAtUtc);

public sealed record AcceptFollowUpResponse(FollowUpRequestResponse Request, SessionResponse Session);

public sealed class CreateFollowUpRequestValidator : AbstractValidator<CreateFollowUpRequest>
{
    public CreateFollowUpRequestValidator()
    {
        RuleFor(x => x.RequestedStartUtc).NotNull().WithMessage("Pick a day and time for the call.");
        RuleFor(x => x.Note).MaximumLength(FollowUpRequest.MaxNoteLength);
    }
}

/// <summary>
/// The parent's monthly follow-up call: a 30-minute online call with the coach about their child,
/// free, at most one a calendar month per child, never on the day it is asked for. The parent asks
/// (as their child, X-Athlete-Id); the coach accepts, making a FollowUpCall session, or declines.
/// The athlete never sees any of it.
/// </summary>
public static class FollowUpEndpoints
{
    private const string ProblemJson = "application/problem+json";

    private static readonly Error NotFound = new(ApiErrorCodes.FollowUpRequestNotFound,
        "No such follow-up request.", StatusCodes.Status404NotFound);
    private static readonly Error NotPending = new(ApiErrorCodes.FollowUpRequestNotPending,
        "This follow-up request has already been answered or cancelled.", StatusCodes.Status409Conflict);
    private static readonly Error TooSoon = new(ApiErrorCodes.FollowUpTooSoon,
        "Pick a day from tomorrow on: a follow-up call can't be on the same day.", StatusCodes.Status400BadRequest);
    private static readonly Error MonthTaken = new(ApiErrorCodes.FollowUpMonthTaken,
        "There is already a follow-up call that month. One a month: pick another month.", StatusCodes.Status409Conflict);
    private static readonly Error ParentOnly = new(ApiErrorCodes.ParentOnly,
        "Only a parent can ask for a follow-up call.", StatusCodes.Status403Forbidden);
    private static readonly Error InThePast = new(ApiErrorCodes.ValidationFailed,
        "Pick a time in the future.", StatusCodes.Status400BadRequest);

    public static IEndpointRouteBuilder MapFollowUpEndpoints(this IEndpointRouteBuilder app)
    {
        var mine = app.MapGroup("/api/v1/me/follow-up-requests")
            .WithTags("Follow-up calls")
            .RequireAuthorization("AthleteOnly")
            .ParentActsForAthlete();

        mine.MapPost(string.Empty, Create)
            .WithName("CreateFollowUpRequest")
            .WithSummary("A parent asks for their monthly follow-up call about the child.")
            .WithDescription(
                "Parents only, as their child (X-Athlete-Id); an athlete is 403 PARENT_ONLY. " +
                "{ requestedStartUtc, note? }. The call is 30 minutes, online and free. " +
                "requestedStartUtc must be from tomorrow on in the coach's calendar, else 400 " +
                "FOLLOW_UP_TOO_SOON. One a calendar month per child: a pending or accepted request " +
                "for that month is 409 FOLLOW_UP_MONTH_TAKEN (declined and cancelled ones don't " +
                "count). The coach is notified.")
            .Produces<FollowUpRequestResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson);

        mine.MapGet(string.Empty, ListMine)
            .WithName("ListMyFollowUpRequests")
            .WithSummary("The child's follow-up requests, newest call first.")
            .Produces<IReadOnlyList<FollowUpRequestResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        mine.MapPost("/{id:guid}/cancel", CancelMine)
            .WithName("CancelMyFollowUpRequest")
            .WithSummary("Withdraw a follow-up request the coach has not answered.")
            .WithDescription(
                "Pending only, else 409 FOLLOW_UP_REQUEST_NOT_PENDING. An accepted call is " +
                "cancelled as a session: POST /sessions/{sessionId}/cancel.")
            .Produces<FollowUpRequestResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson);

        var admin = app.MapGroup("/api/v1/follow-up-requests")
            .WithTags("Follow-up calls")
            .RequireAuthorization("AdminOnly");

        admin.MapGet(string.Empty, List)
            .WithName("ListFollowUpRequests")
            .WithSummary("The coach's follow-up requests, one status at a time.")
            .WithDescription(
                "status: Pending (default), Accepted, Declined or Cancelled - the coach's tabs. " +
                "Pending soonest call first; the others most recently answered first, up to 100.")
            .Produces<IReadOnlyList<FollowUpRequestResponse>>();

        admin.MapGet("/{id:guid}", Detail)
            .WithName("GetFollowUpRequest")
            .Produces<FollowUpRequestResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        admin.MapPost("/{id:guid}/accept", Accept)
            .WithName("AcceptFollowUpRequest")
            .WithSummary("Accept: the call goes on the schedule as a Follow-up call session.")
            .WithDescription(
                "{ startUtc? } moves it to another time (in the future). The session is online, 30 " +
                "minutes, takes nothing from any package, and is shown to the parent and the coach " +
                "only. The parent is notified. Not pending is 409 FOLLOW_UP_REQUEST_NOT_PENDING.")
            .Produces<AcceptFollowUpResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson);

        admin.MapPost("/{id:guid}/decline", Decline)
            .WithName("DeclineFollowUpRequest")
            .WithSummary("Decline; the parent is notified and may ask again.")
            .Produces<FollowUpRequestResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson);

        return app;
    }

    // ------------------------------------------------------------------ parent

    private static async Task<IResult> Create(
        CreateFollowUpRequest request, IValidator<CreateFollowUpRequest> validator, AppDbContext db,
        NotificationPublisher publisher, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (principal.ActingParentId() is not { } parentId) return ParentOnly.ToProblem(http);
        if (await ChildAsync(db, principal, ct) is not { } child) return Results.Unauthorized();

        var zone = await CoachZoneAsync(db, child.CoachId, ct);
        var now = clock.UtcNow;
        var start = DateTime.SpecifyKind(request.RequestedStartUtc!.Value.ToUniversalTime(), DateTimeKind.Utc);

        // Never the same day: from the coach's next midnight on.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        if (start < Utc(today.AddDays(1), zone)) return TooSoon.ToProblem(http);

        var (monthStart, monthEnd) = MonthOf(start, zone);
        if (await db.FollowUpRequests.AnyAsync(x => x.AthleteProfileId == child.ProfileId
                && (x.Status == FollowUpRequestStatus.Pending || x.Status == FollowUpRequestStatus.Accepted)
                && x.RequestedStartUtc >= monthStart && x.RequestedStartUtc < monthEnd, ct))
            return MonthTaken.ToProblem(http);

        var followUp = FollowUpRequest.Create(child.CoachId, child.ProfileId, parentId, start, request.Note, now);
        db.FollowUpRequests.Add(followUp);
        await db.SaveChangesAsync(ct);

        var response = (await ReadAsync(db, [followUp.Id], ct)).Single();
        await publisher.PublishAsync(new NotificationDraft(child.CoachId, NotificationType.FollowUpRequested,
            "Follow-up call requested",
            $"{response.ParentName} ({response.AthleteName}'s parent) asked for a follow-up call.",
            NotificationLinks.AdminFollowUpRequest(followUp.Id), followUp.Id,
            $"follow-up:{followUp.Id}:requested"), CancellationToken.None);

        return Results.Created($"/api/v1/me/follow-up-requests/{followUp.Id}", response);
    }

    private static async Task<IResult> ListMine(AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (principal.ActingParentId() is null) return ParentOnly.ToProblem(http);
        if (await ChildAsync(db, principal, ct) is not { } child) return Results.Unauthorized();
        var ids = await db.FollowUpRequests.AsNoTracking()
            .Where(x => x.AthleteProfileId == child.ProfileId)
            .OrderByDescending(x => x.RequestedStartUtc).Select(x => x.Id).Take(100).ToListAsync(ct);
        return Results.Ok(await ReadAsync(db, ids, ct));
    }

    private static async Task<IResult> CancelMine(
        Guid id, AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (principal.ActingParentId() is not { } parentId) return ParentOnly.ToProblem(http);
        if (await ChildAsync(db, principal, ct) is not { } child) return Results.Unauthorized();
        var followUp = await db.FollowUpRequests.SingleOrDefaultAsync(x => x.Id == id && x.AthleteProfileId == child.ProfileId, ct);
        if (followUp is null) return NotFound.ToProblem(http);
        if (followUp.Cancel(parentId, clock.UtcNow).IsFailure) return NotPending.ToProblem(http);
        await db.SaveChangesAsync(ct);
        return Results.Ok((await ReadAsync(db, [id], ct)).Single());
    }

    // ------------------------------------------------------------------- coach

    private static async Task<IResult> List(
        AppDbContext db, ClaimsPrincipal principal, CancellationToken ct, FollowUpRequestStatus status = FollowUpRequestStatus.Pending)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        var query = db.FollowUpRequests.AsNoTracking().Where(x => x.CoachId == coachId && x.Status == status);
        query = status == FollowUpRequestStatus.Pending
            ? query.OrderBy(x => x.RequestedStartUtc)
            : query.OrderByDescending(x => x.ResolvedAtUtc);
        var ids = await query.Select(x => x.Id).Take(100).ToListAsync(ct);
        return Results.Ok(await ReadAsync(db, ids, ct));
    }

    private static async Task<IResult> Detail(Guid id, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        if (!await db.FollowUpRequests.AnyAsync(x => x.Id == id && x.CoachId == coachId, ct)) return NotFound.ToProblem(http);
        return Results.Ok((await ReadAsync(db, [id], ct)).Single());
    }

    private static async Task<IResult> Accept(
        Guid id, AcceptFollowUpRequest request, AppDbContext db, NotificationPublisher publisher, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var coachUserId, out var coachId)) return Results.Unauthorized();
        var now = clock.UtcNow;
        if (request.StartUtc is { } moved && moved.ToUniversalTime() <= now) return InThePast.ToProblem(http);

        Session session;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // Serialises two accepts of one request: the second finds it no longer pending.
            await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "FollowUpRequests" WHERE "Id" = {id} FOR UPDATE""", ct);
            var followUp = await db.FollowUpRequests.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
            if (followUp is null) return NotFound.ToProblem(http);
            if (followUp.Status != FollowUpRequestStatus.Pending) return NotPending.ToProblem(http);

            var start = request.StartUtc is { } chosen
                ? DateTime.SpecifyKind(chosen.ToUniversalTime(), DateTimeKind.Utc)
                : followUp.RequestedStartUtc;
            session = Session.CreateFollowUpCall(coachId, followUp.AthleteProfileId, start, FollowUpRequest.DurationMinutes, now);
            db.Sessions.Add(session);
            followUp.Accept(session.Id, start, coachUserId, now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        var response = (await ReadAsync(db, [id], ct)).Single();
        var zone = await ParentZoneAsync(db, response.ParentUserId, coachId, ct);
        await publisher.PublishAsync(new NotificationDraft(response.ParentUserId, NotificationType.FollowUpAccepted,
            "Follow-up call confirmed",
            $"Your follow-up call about {response.AthleteName} is {NotificationText.When(session.ScheduledStartUtc, zone, now)}.",
            NotificationLinks.ParentFollowUpRequest(response.AthleteId, id), id,
            $"follow-up:{id}:accepted"), CancellationToken.None);

        return Results.Ok(new AcceptFollowUpResponse(response, session.ToResponse(response.AthleteName)));
    }

    private static async Task<IResult> Decline(
        Guid id, AppDbContext db, NotificationPublisher publisher, IClock clock, ClaimsPrincipal principal,
        HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var coachUserId, out var coachId)) return Results.Unauthorized();
        var followUp = await db.FollowUpRequests.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (followUp is null) return NotFound.ToProblem(http);
        if (followUp.Decline(coachUserId, clock.UtcNow).IsFailure) return NotPending.ToProblem(http);
        await db.SaveChangesAsync(ct);

        var response = (await ReadAsync(db, [id], ct)).Single();
        await publisher.PublishAsync(new NotificationDraft(response.ParentUserId, NotificationType.FollowUpDeclined,
            "Follow-up call declined",
            $"Your follow-up call about {response.AthleteName} couldn't go ahead at that time. You can ask for another time.",
            NotificationLinks.ParentFollowUpRequest(response.AthleteId, id), id,
            $"follow-up:{id}:declined"), CancellationToken.None);
        return Results.Ok(response);
    }

    // ----------------------------------------------------------------- helpers

    private sealed record ChildRef(Guid ProfileId, Guid CoachId);

    /// <summary>The athlete the request is for (the parent's child, after the parent gate).</summary>
    private static async Task<ChildRef?> ChildAsync(AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return null;
        return await db.AthleteProfiles.AsNoTracking()
            .Where(x => x.UserId == userId && x.CoachId == coachId)
            .Select(x => new ChildRef(x.Id, x.CoachId)).SingleOrDefaultAsync(ct);
    }

    private static async Task<TimeZoneInfo> CoachZoneAsync(AppDbContext db, Guid coachId, CancellationToken ct) =>
        DashboardPeriods.Resolve(await db.Users.AsNoTracking().Where(x => x.Id == coachId)
            .Select(x => x.TimeZone).SingleOrDefaultAsync(ct));

    /// <summary>The parent's zone, or the coach's while the parent's is still the default UTC.</summary>
    private static async Task<string> ParentZoneAsync(AppDbContext db, Guid parentId, Guid coachId, CancellationToken ct)
    {
        var zones = await db.Users.AsNoTracking().Where(x => x.Id == parentId || x.Id == coachId)
            .Select(x => new { x.Id, x.TimeZone }).ToListAsync(ct);
        var parent = zones.FirstOrDefault(x => x.Id == parentId)?.TimeZone;
        return parent is null or "UTC" ? zones.FirstOrDefault(x => x.Id == coachId)?.TimeZone ?? "UTC" : parent;
    }

    private static DateTime Utc(DateOnly day, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), zone);

    /// <summary>The calendar month (in the coach's zone) a moment falls in, as UTC bounds.</summary>
    private static (DateTime Start, DateTime End) MonthOf(DateTime utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        var first = new DateOnly(local.Year, local.Month, 1);
        return (Utc(first, zone), Utc(first.AddMonths(1), zone));
    }

    private static async Task<IReadOnlyList<FollowUpRequestResponse>> ReadAsync(
        AppDbContext db, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var rows = await (
            from followUp in db.FollowUpRequests.AsNoTracking()
            where ids.Contains(followUp.Id)
            join profile in db.AthleteProfiles.AsNoTracking() on followUp.AthleteProfileId equals profile.Id
            join athlete in db.Users.AsNoTracking() on profile.UserId equals athlete.Id
            join parent in db.Users.AsNoTracking() on followUp.RequestedByUserId equals parent.Id
            select new FollowUpRequestResponse(
                followUp.Id, profile.Id, athlete.FullName ?? athlete.Email, parent.Id, parent.FullName ?? parent.Email,
                followUp.RequestedStartUtc, FollowUpRequest.DurationMinutes, followUp.Note, followUp.Status,
                followUp.SessionId, followUp.CreatedAtUtc, followUp.ResolvedAtUtc))
            .ToListAsync(ct);
        // In the order asked for.
        return ids.Select(id => rows.Single(x => x.Id == id)).ToList();
    }
}
