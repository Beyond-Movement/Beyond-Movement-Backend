using BeyondMovement.Api.Parents;
using BeyondMovement.Api.Middleware;
using BeyondMovement.Api.Scheduling;
using System.Text;
using System.Security.Claims;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Scheduling.Features;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;

namespace BeyondMovement.Api.Endpoints;

public static class SchedulingEndpoints
{
    private const string ProblemJson = "application/problem+json";

    /// <summary>The bound the handler enforces, and the bound the contract advertises.</summary>
    private const int MaxIdempotencyKeyLength = 100;

    public static IEndpointRouteBuilder MapSchedulingEndpoints(this IEndpointRouteBuilder app)
    {
        var booking = app.MapGroup("/api/v1/scheduling").WithTags("Scheduling");

        booking.MapGet("/session-types", GetTypes)
            .ParentActsForAthlete()
            .WithName("GetBookableSessionTypes")
            .WithSummary("The session types the athlete may book, or a session may be moved to.")
            .WithDescription(
                "Read live from Calendly on every call, and filtered twice: the event type must be " +
                "active in Calendly and mapped in this API's configuration, so a paused or unmapped " +
                "type never reaches the app. id is the Calendly event type's trailing identifier and " +
                "is what /availability and POST /bookings take - it is not a database id. locations " +
                "is what Calendly offers for that type: empty means there is no location choice to " +
                "make, one entry means it is fixed, and more than one means the athlete must choose " +
                "and send the chosen kind as locationKind when booking. Returns 503 " +
                "CALENDLY_UNAVAILABLE when Calendly is not configured or is not answering - that is " +
                "a transient failure, not an empty catalogue, and must not be shown as 'no sessions " +
                "available'.")
            .Produces<IReadOnlyList<BookableSessionType>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        booking.MapGet("/session-types/{eventTypeId}/availability", GetAvailability)
            .ParentActsForAthlete()
            .WithName("GetSessionTypeAvailability")
            .WithSummary("Bookable start times for one session type, in a UTC window.")
            .WithDescription(
                "fromUtc and toUtc are both required, must both carry a UTC offset (Z), must be in " +
                "order, must end in the future, and may span at most 7 days - anything else is 400 " +
                "AVAILABILITY_RANGE_INVALID. A window that has already begun is answered from now: " +
                "slots in the past are never offered, and asking for this week from its first day " +
                "is not an error. Seven is " +
                "Calendly's own limit on an availability query, not a choice made here: ask for a " +
                "month a week at a time. Each slot carries " +
                "startUtc and endUtc, the end computed from the session type's duration, so the " +
                "client never has to add the minutes itself. The list is a snapshot: a slot can be " +
                "taken between this call and the booking, which is why POST /bookings re-checks and " +
                "can still answer 409 SLOT_UNAVAILABLE. An unknown or unmapped eventTypeId is 404 " +
                "EVENT_TYPE_INVALID.")
            .Produces<IReadOnlyList<AvailableSlot>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        booking.MapPost("/bookings", Book)
            .ParentActsForAthlete()
            .RequireActiveAccount()
            .RequireAuthorization("AthleteOnly")
            .WithName("BookSession")
            .WithSummary("Book one available slot for the calling athlete.")
            .WithDescription(
                "Always books for the caller's own athlete profile - there is no athlete id in the " +
                "body and an Admin cannot book on someone's behalf here. Idempotency-Key is required " +
                "and is remembered per athlete: replaying the same key returns the session that key " +
                "already created rather than booking a second one, and returns 409 " +
                "BOOKING_IN_PROGRESS with Retry-After while the first attempt is still in flight. " +
                "Generate the key once per booking attempt and keep it across retries. " +
                "WITHOUT AN ACTIVE PACKAGE an athlete may hold ONE upcoming booking (Scheduled, not " +
                "an observation); booking another answers 409 PACKAGE_REQUIRED_TO_BOOK_MORE until " +
                "the coach confirms a package payment. startUtc must " +
                "be UTC, in the future, and match an available slot exactly; timeZone is an IANA " +
                "name such as Africa/Cairo and is what the Calendly invitation is written in. " +
                "locationKind is required only when the session type offers a choice - 400 " +
                "LOCATION_REQUIRED and LOCATION_INVALID say which. Returns 201 with the created " +
                "session, including meetingUrl for an online session and the rescheduleUrl the app " +
                "opens later.")
            .AddOpenApiOperationTransformer(DeclareIdempotencyKey)
            .Produces<SessionResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        booking.MapPost("/athletes/{athleteProfileId:guid}/bookings", BookForAthlete)
            .RequireAuthorization("AdminOnly")
            .WithName("BookSessionForAthlete")
            .WithSummary("The coach books one of her Calendly slots for an athlete.")
            .WithDescription(
                "The same booking as POST /scheduling/bookings - a real Calendly booking, so the slot " +
                "is taken on Calendly too - made by the coach for the athlete whose profile id is in " +
                "the route. Body, Idempotency-Key and errors are as there. The athlete is told it is " +
                "booked; the coach, who made it, is not. The one-booking-without-a-package rule is " +
                "the athlete's and does not bind the coach. For a time outside Calendly, use " +
                "POST /sessions/manual instead.")
            .Produces<SessionResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson);

        booking.MapPost("/refresh", RefreshScheduling)
            .RequireAuthorization("AdminOnly")
            .WithName("RefreshScheduling")
            .WithSummary("Reconcile this API's sessions against Calendly now and report what changed.")
            .WithDescription(
                "Admin-only (the 'Sync Calendly' button), not something the athlete app calls. The " +
                "comparison runs while the request waits - typically a few seconds - so when 200 " +
                "arrives the sessions endpoints already show the result; read them again. The body " +
                "counts what happened: created, updated (rescheduled) and cancelled sessions, and " +
                "unmatched - bookings that could not become sessions, most often because the " +
                "booking email belongs to no athlete. Only bookings made with a registered " +
                "athlete's email ever become sessions. A run already in progress (the scheduled " +
                "15-minute one) finishes first. 503 CALENDLY_UNAVAILABLE when Calendly is not " +
                "configured or could not be reached; nothing changed.")
            .Produces<CalendlySyncSummary>(StatusCodes.Status200OK)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        // A parent sees, cancels and moves their child's sessions, as their child.
        var sessions = app.MapGroup("/api/v1/sessions").WithTags("Sessions").ParentActsForAthlete();

        sessions.MapGet(string.Empty, List)
            .WithName("ListSessions")
            .WithSummary("The caller's sessions, earliest start first, one page at a time.")
            .WithDescription(
                "An athlete sees only their own sessions and athleteProfileId is ignored for them; " +
                "an Admin sees the coach's sessions and may narrow to one athlete with it. fromUtc " +
                "is inclusive and toUtc exclusive, both UTC. limit is clamped to 1-100, and 0 means " +
                "30. cursor carries the start time the next page resumes after - treat it as opaque " +
                "and pass nextCursor back unchanged. A null nextCursor is the last page; a non-null " +
                "one means at least one more session follows, so page until it is null rather than " +
                "until a short page. An athlete with no profile gets an empty page, not an error. " +
                "athleteName is carried on every session so an Admin schedule can be drawn without " +
                "a second call per row; it is the athlete's full name, or their email address if " +
                "they have not completed their profile yet.")
            .Produces<SessionPage>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson);

        sessions.MapGet("/upcoming", Upcoming)
            .WithName("GetUpcomingSessions")
            .WithSummary("The caller's next scheduled sessions, for the home screen.")
            .WithDescription(
                "The same page shape as /sessions: Scheduled sessions that have not ended yet, so " +
                "one already under way stays listed until its end time and a cancelled session " +
                "never appears here. limit " +
                "is clamped to 1-100 and 0 means 10. nextCursor is filled in on the same terms as " +
                "/sessions; to walk the whole list, continue with /sessions rather than paging this " +
                "endpoint.")
            .Produces<SessionPage>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson);

        sessions.MapGet("/{id:guid}", Detail)
            .WithName("GetSession")
            .WithSummary("One session, if it belongs to the caller.")
            .WithDescription(
                "The same object the list returns, so one model serves both. A session that does " +
                "not exist and a session belonging to another athlete are both 404 " +
                "SESSION_NOT_FOUND - deliberately indistinguishable, so an id cannot be probed for " +
                "existence.")
            .Produces<SessionResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        sessions.MapPost("/{id:guid}/cancel", Cancel)
            .WithName("CancelSession")
            .WithSummary("Cancel a session, in Calendly and here.")
            .WithDescription(
                "Cancels in Calendly first and only then locally, so the two cannot disagree: if " +
                "Calendly refuses, the session is left scheduled and the call is 503 with nothing " +
                "changed. Returns the updated session with status Cancelled, so the client can " +
                "replace its copy from the response without re-reading. Cancelling an " +
                "already-cancelled session succeeds and returns it unchanged, which makes a " +
                "repeated tap safe. reason is optional and is passed on to Calendly. " +
                "ATHLETES may cancel only until athleteChangeDeadlineUtc, 24 hours before the start; " +
                "after it this answers 409 CHANGE_WINDOW_CLOSED and nothing changes. The Admin may " +
                "cancel at any time.")
            .Produces<SessionResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        sessions.MapGet("/{id:guid}/calendar-link", CalendarLink)
            .WithName("GetSessionCalendarLink")
            .WithSummary("A link that adds this session to the phone's calendar.")
            .WithDescription(
                "Returns { path }: an API path, valid for a day, to an iCalendar (.ics) file for this " +
                "session. Prefix it with the API's address and open it in the browser - iPhone, " +
                "Android and desktop calendars offer to add the event. It needs no sign-in, because " +
                "the calendar app opens it, which is why it is signed and short-lived.")
            .Produces<CalendarLinkResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        sessions.MapGet("/{id:guid}/meeting-link", MeetingLink)
            .WithName("GetSessionMeetingLink")
            .WithSummary("The session's video meeting link, fetched from Calendly if it is missing.")
            .WithDescription(
                "Returns { url }: the Zoom or Google Meet join link, or null when the session has none. " +
                "Calendly creates a Zoom meeting a moment after the booking, so a session can be saved " +
                "before its link exists; this asks Calendly for that one event and keeps the link.")
            .Produces<MeetingLinkResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        sessions.MapPost("/{id:guid}/reschedule", RescheduleInApp)
            .RequireActiveAccount()
            .WithName("RescheduleSession")
            .WithSummary("Move a session to a new time, in the app.")
            .WithDescription(
                "Pick the new time from GET /scheduling/session-types/{eventTypeId}/availability with the " +
                "session's eventTypeId, then send startUtc, timeZone, and locationKind/location exactly " +
                "as for a booking. Requires an Idempotency-Key header; retrying with the same key " +
                "returns the session the first attempt created. The new time is booked first and the " +
                "old one cancelled second; if the old one cannot be cancelled the new booking is " +
                "undone and nothing changes. Returns 201 with the NEW session (a new id): the old one " +
                "becomes Cancelled. ATHLETES may move a session only until athleteChangeDeadlineUtc " +
                "(409 CHANGE_WINDOW_CLOSED); the Admin always may. 409 SESSION_NOT_RESCHEDULABLE for a " +
                "session that is not scheduled or was never booked through Calendly (observations); " +
                "409 SLOT_UNAVAILABLE when the time has gone.")
            .Produces<SessionResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        sessions.MapGet("/{id:guid}/reschedule", Reschedule)
            .WithName("GetSessionRescheduleUrl")
            .WithSummary("The Calendly reschedule link for a session.")
            .WithDescription(
                "Open url in a browser or web view; rescheduling itself happens in Calendly, not " +
                "here, and reaches this API as a webhook, so re-read the session afterwards rather " +
                "than assuming the new time. 404 SESSION_NOT_FOUND covers all three of an unknown " +
                "id, someone else's session, and a session Calendly gave no reschedule link for. " +
                "ATHLETES get the link only until athleteChangeDeadlineUtc, 24 hours before the " +
                "start; after it this answers 409 CHANGE_WINDOW_CLOSED. The Admin always gets it.")
            .Produces<RescheduleUrlResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        app.MapGet("/api/v1/calendar/sessions/{id:guid}.ics", CalendarFile)
            .AllowAnonymous()
            .WithTags("Scheduling")
            .WithName("GetSessionCalendarFile")
            .WithSummary("The .ics file behind a calendar link. Signed; no sign-in.")
            .Produces(StatusCodes.Status200OK, contentType: "text/calendar")
            .Produces(StatusCodes.Status404NotFound);

        app.MapPost("/api/v1/webhooks/calendly", ReceiveWebhook)
            .AllowAnonymous().WithTags("Calendly webhooks")
            .DisableAntiforgery();
        return app;
    }

    /// <summary>
    /// The header binds as optional so that a missing one becomes IDEMPOTENCY_KEY_REQUIRED like
    /// every other error in this API, rather than a bare framework 400 carrying no error code. The
    /// contract still has to say it is required, and carry the same length bound the handler
    /// enforces, or a client learns of either only by being rejected.
    /// </summary>
    private static Task DeclareIdempotencyKey(
        OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        if (operation.Parameters?.SingleOrDefault(x => x.Name == "Idempotency-Key") is OpenApiParameter parameter)
        {
            parameter.Required = true;

            if (parameter.Schema is OpenApiSchema schema)
                schema.MaxLength = MaxIdempotencyKeyLength;
        }

        return Task.CompletedTask;
    }

    private static async Task<IResult> GetTypes(SchedulingService service, HttpContext http, CancellationToken ct)
    {
        var result = await service.GetBookableTypesAsync(ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> GetAvailability(string eventTypeId, DateTime fromUtc, DateTime toUtc,
        SchedulingService service, HttpContext http, CancellationToken ct)
    {
        var result = await service.GetAvailabilityAsync(eventTypeId, fromUtc, toUtc, ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> Book(BookSessionRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        IValidator<BookSessionRequest> validator,
        SchedulingService service, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        var key = idempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxIdempotencyKeyLength)
            return SchedulingErrors.IdempotencyKeyRequired.ToProblem(http);
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();
        var athlete = await db.AthleteProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == userId && x.CoachId == coachId, ct);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
        if (athlete is null || user?.FullName is null) return SchedulingErrors.SessionNotFound.ToProblem(http);

        // One booking without a confirmed package, then no more until the payment is confirmed.
        // A retry of a booking already made is not a new one, so it is let through.
        var hasPackage = await db.PurchasedPackages.AnyAsync(x =>
            x.AthleteProfileId == athlete.Id && x.Status == PurchasedPackageStatus.Active, ct);
        if (!hasPackage
            && !await db.BookingOperations.AnyAsync(x => x.AthleteProfileId == athlete.Id && x.IdempotencyKey == key, ct)
            && await db.Sessions.AnyAsync(x => x.AthleteProfileId == athlete.Id
                && x.Status == SessionStatus.Scheduled && x.DeliveryType != DeliveryType.Observation, ct))
            return SchedulingErrors.PackageRequiredToBookMore.ToProblem(http);

        // Booked in the child's name and email, so Calendly and the package are the child's; the
        // parent, when it was one, is recorded as who booked.
        var parentId = principal.ActingParentId();
        var result = await service.BookAsync(coachId, athlete.Id, user.FullName, user.Email, key, request,
            parentId ?? userId, ct, parentId is null ? SchedulingActor.Athlete : SchedulingActor.Parent);
        return result.IsSuccess ? Results.Created($"/api/v1/sessions/{result.Value.Id}", result.Value) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> BookForAthlete(Guid athleteProfileId, BookSessionRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        IValidator<BookSessionRequest> validator,
        SchedulingService service, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        var key = idempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxIdempotencyKeyLength)
            return SchedulingErrors.IdempotencyKeyRequired.ToProblem(http);
        if (!principal.TryGetIdentity(out var adminUserId, out var coachId)) return Results.Unauthorized();
        var athlete = await (from profile in db.AthleteProfiles
                             join user in db.Users on profile.UserId equals user.Id
                             where profile.Id == athleteProfileId && profile.CoachId == coachId
                                   && profile.DeletedAtUtc == null
                             select new { user.FullName, user.Email }).SingleOrDefaultAsync(ct);
        if (athlete is null) return PricingErrors.AthleteNotFound.ToProblem(http);
        var result = await service.BookAsync(coachId, athleteProfileId, athlete.FullName ?? athlete.Email,
            athlete.Email, key, request, adminUserId, ct, SchedulingActor.Coach);
        return result.IsSuccess ? Results.Created($"/api/v1/sessions/{result.Value.Id}", result.Value) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> RefreshScheduling(
        ICalendlyReconciler reconciler, ICalendlyClient calendly, HttpContext http, CancellationToken ct)
    {
        // Sync means "show me Calendly as it is now", links included: what she just changed
        // there should not wait out the few minutes the event types are remembered for.
        calendly.ForgetEventTypes();
        try
        {
            var summary = await reconciler.ReconcileNowAsync(ct);
            return summary is null
                ? SchedulingErrors.CalendlyUnavailable.ToProblem(http)
                : Results.Ok(summary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The run has already recorded and logged its failure; the Admin only needs to know
            // that nothing changed and that trying again later is the remedy.
            return SchedulingErrors.CalendlyUnavailable.ToProblem(http);
        }
    }

    private static Task<IResult> List(DateTime? fromUtc, DateTime? toUtc, Guid? athleteProfileId,
        SessionStatus? status, int limit, string? cursor, AppDbContext db, ClaimsPrincipal principal, CancellationToken ct) =>
        Page(fromUtc, toUtc, athleteProfileId, status, limit, cursor, endsAfterUtc: null, db, principal, ct);

    /// <param name="endsAfterUtc">Keeps only sessions still running or yet to start at this moment.</param>
    private static async Task<IResult> Page(DateTime? fromUtc, DateTime? toUtc, Guid? athleteProfileId,
        SessionStatus? status, int limit, string? cursor, DateTime? endsAfterUtc, AppDbContext db,
        ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();
        var take = Math.Clamp(limit == 0 ? 30 : limit, 1, 100);
        var query = db.Sessions.AsNoTracking().Where(x => x.CoachId == coachId);
        if (principal.IsInRole(nameof(UserRole.Athlete)))
        {
            var ownId = await db.AthleteProfiles.Where(x => x.UserId == userId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
            if (ownId is null) return Results.Ok(new SessionPage([], null));
            query = query.Where(x => x.AthleteProfileId == ownId);
            // A follow-up call is between the parent and the coach: not on the athlete's own list.
            if (principal.ActingParentId() is null) query = query.Where(x => x.DeliveryType != DeliveryType.FollowUpCall);
        }
        else if (athleteProfileId is not null) query = query.Where(x => x.AthleteProfileId == athleteProfileId);
        if (fromUtc is not null) query = query.Where(x => x.ScheduledStartUtc >= fromUtc);
        if (toUtc is not null) query = query.Where(x => x.ScheduledStartUtc < toUtc);
        if (endsAfterUtc is not null) query = query.Where(x => x.ScheduledEndUtc > endsAfterUtc);
        if (status is not null) query = query.Where(x => x.Status == status);
        if (DateTime.TryParse(cursor, out var before)) query = query.Where(x => x.ScheduledStartUtc > before.ToUniversalTime());
        var rows = await (from session in query.OrderBy(x => x.ScheduledStartUtc).Take(take + 1)
                          join profile in db.AthleteProfiles on session.AthleteProfileId equals profile.Id
                          join user in db.Users on profile.UserId equals user.Id
                          orderby session.ScheduledStartUtc
                          select new { Session = session, AthleteName = user.FullName ?? user.Email })
                         .ToListAsync(ct);
        var next = rows.Count > take ? rows[take - 1].Session.ScheduledStartUtc.ToString("O") : null;
        var page = rows.Take(take).ToList();
        var bookedBy = await ParentBookersAsync(page.Select(x => x.Session.Id).ToList(), db, ct);
        return Results.Ok(new SessionPage(
            page.Select(x => x.Session.ToResponse(x.AthleteName) with
            {
                BookedByParentName = bookedBy.GetValueOrDefault(x.Session.Id)
            }).ToArray(), next));
    }

    private static Task<IResult> Upcoming(int limit, AppDbContext db, IClock clock, ClaimsPrincipal principal, CancellationToken ct) =>
        // Until it ends, not until it starts: a 22:00 session stays on Home until 23:00.
        Page(null, null, null, SessionStatus.Scheduled, limit == 0 ? 10 : limit, null, clock.UtcNow, db, principal, ct);

    private static async Task<IResult> Detail(Guid id, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var session = await OwnedSession(id, db, principal, ct);
        if (session is null) return SchedulingErrors.SessionNotFound.ToProblem(http);
        var athleteName = await AthleteName(session.AthleteProfileId, db, ct);
        if (athleteName is null) return SchedulingErrors.SessionNotFound.ToProblem(http);
        var bookedBy = await ParentBookersAsync([session.Id], db, ct);
        return Results.Ok(session.ToResponse(athleteName) with { BookedByParentName = bookedBy.GetValueOrDefault(session.Id) });
    }

    private static async Task<IResult> Cancel(Guid id, CancelSessionRequest request, SchedulingService service,
        AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var session = await OwnedSession(id, db, principal, ct, tracked: true);
        if (session is null) return SchedulingErrors.SessionNotFound.ToProblem(http);

        // Athletes may change a session only up to 24 hours before it; the coach always may.
        // An already-cancelled session is left to CancelAsync, so a repeated tap stays a success.
        if (IsAthlete(principal) && session.Status == SessionStatus.Scheduled && !session.AthleteMayChange(clock.UtcNow))
            return SchedulingErrors.ChangeWindowClosed.ToProblem(http);

        // Read the name before cancelling, so an unresolvable athlete is a 404 rather than a
        // session cancelled in Calendly and then reported as not found.
        var athleteName = await AthleteName(session.AthleteProfileId, db, ct);
        if (athleteName is null) return SchedulingErrors.SessionNotFound.ToProblem(http);

        principal.TryGetUserId(out var actorUserId);
        var result = await service.CancelAsync(session, request.Reason, principal.ActingParentId() ?? actorUserId, ct,
            Actor(principal));
        return result.IsSuccess ? Results.Ok(session.ToResponse(athleteName)) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> Reschedule(Guid id, AppDbContext db, IClock clock, ClaimsPrincipal principal,
        HttpContext http, CancellationToken ct)
    {
        var session = await OwnedSession(id, db, principal, ct);
        if (session?.RescheduleUrl is null) return SchedulingErrors.SessionNotFound.ToProblem(http);
        if (IsAthlete(principal) && !session.AthleteMayChange(clock.UtcNow))
            return SchedulingErrors.ChangeWindowClosed.ToProblem(http);
        return Results.Ok(new RescheduleUrlResponse(session.RescheduleUrl));
    }

    private static bool IsAthlete(ClaimsPrincipal principal) => principal.IsInRole(nameof(UserRole.Athlete));

    private static SchedulingActor Actor(ClaimsPrincipal principal) =>
        principal.ActingParentId() is not null ? SchedulingActor.Parent
        : IsAthlete(principal) ? SchedulingActor.Athlete
        : SchedulingActor.Coach;

    private static async Task<IResult> CalendarLink(Guid id, AppDbContext db, SessionCalendar calendar, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var session = await OwnedSession(id, db, principal, ct);
        return session is null
            ? SchedulingErrors.SessionNotFound.ToProblem(http)
            : Results.Ok(new CalendarLinkResponse(calendar.LinkPath(session.Id, clock.UtcNow)));
    }

    private static async Task<IResult> MeetingLink(Guid id, AppDbContext db, ICalendlyClient calendly, IClock clock,
        ClaimsPrincipal principal, HttpContext http, ILogger<SchedulingEndpointsLog> logger, CancellationToken ct)
    {
        var session = await OwnedSession(id, db, principal, ct, tracked: true);
        if (session is null) return SchedulingErrors.SessionNotFound.ToProblem(http);
        if (IsLink(session.MeetingUrl) || session.CalendlyEventUri is null || session.Status != SessionStatus.Scheduled)
            return Results.Ok(new MeetingLinkResponse(IsLink(session.MeetingUrl) ? session.MeetingUrl : null));
        try
        {
            var url = await calendly.GetMeetingUrlAsync(session.CalendlyEventUri, ct);
            if (url is null) return Results.Ok(new MeetingLinkResponse(null));
            session.RecordMeetingUrl(url, clock.UtcNow);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new MeetingLinkResponse(url));
        }
        catch (CalendlyApiException ex)
        {
            // No link is not an error for the page: it shows the platform without the button.
            logger.LogWarning(ex, "Meeting link for session {SessionId} could not be read from Calendly", id);
            return Results.Ok(new MeetingLinkResponse(null));
        }
    }

    private static bool IsLink(string? value) =>
        value is not null && value.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> CalendarFile(Guid id, long exp, string? sig, AppDbContext db,
        SessionCalendar calendar, IClock clock, HttpContext http, CancellationToken ct)
    {
        // A bad, expired or tampered link is simply not found: it reveals nothing about the id.
        if (!calendar.IsValid(id, exp, sig, clock.UtcNow)) return Results.NotFound();
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (session is null) return Results.NotFound();
        var athleteName = await AthleteName(session.AthleteProfileId, db, ct) ?? "Athlete";

        // Inline, not a download. The app opens this in iOS's in-app browser, which cannot save
        // an attachment and just shows a blank page; inline, Safari shows its own event card with
        // "Add to Calendar".
        http.Response.Headers.ContentDisposition =
            $"inline; filename=\"beyond-movement-{session.ScheduledStartUtc:yyyy-MM-dd}.ics\"";
        return Results.Bytes(Encoding.UTF8.GetBytes(SessionCalendar.Ics(session, athleteName, clock.UtcNow)),
            "text/calendar; charset=utf-8");
    }

    private static async Task<IResult> RescheduleInApp(Guid id, RescheduleSessionRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        SchedulingService service, AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        var key = idempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxIdempotencyKeyLength)
            return SchedulingErrors.IdempotencyKeyRequired.ToProblem(http);
        if (string.IsNullOrWhiteSpace(request.TimeZone)) return SchedulingErrors.TimeZoneInvalid.ToProblem(http);
        if (!principal.TryGetUserId(out var actorUserId)) return Results.Unauthorized();

        var session = await OwnedSession(id, db, principal, ct, tracked: true);
        if (session is null) return SchedulingErrors.SessionNotFound.ToProblem(http);

        var athlete = await (from p in db.AthleteProfiles.AsNoTracking()
                             join u in db.Users.AsNoTracking() on p.UserId equals u.Id
                             where p.Id == session.AthleteProfileId
                             select new { u.FullName, u.Email }).SingleOrDefaultAsync(ct);
        if (athlete?.FullName is null) return SchedulingErrors.SessionNotFound.ToProblem(http);

        var athleteActing = IsAthlete(principal);
        if (athleteActing && session.Status == SessionStatus.Scheduled && !session.AthleteMayChange(clock.UtcNow))
            return SchedulingErrors.ChangeWindowClosed.ToProblem(http);

        var result = await service.RescheduleAsync(session, athlete.FullName, athlete.Email, key, request,
            principal.ActingParentId() ?? actorUserId,
            Actor(principal), ct);
        return result.IsSuccess
            ? Results.Created($"/api/v1/sessions/{result.Value.Id}", result.Value)
            : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> ReceiveWebhook(HttpRequest request, AppDbContext db,
        ICalendlyWebhookVerifier verifier, ICalendlyWebhookParser parser, ISchedulingJobScheduler scheduler,
        IClock clock, HttpContext http, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        var json = await reader.ReadToEndAsync(ct);
        if (!verifier.IsValid(json, request.Headers["Calendly-Webhook-Signature"].FirstOrDefault(), clock.UtcNow))
            return SchedulingErrors.CalendlySignatureInvalid.ToProblem(http);
        CalendlyWebhookEnvelope envelope;
        try { envelope = parser.Parse(json); }
        catch (JsonException) { return Results.BadRequest(); }
        if (await db.CalendlyWebhookEvents.AnyAsync(x => x.IdempotencyKey == envelope.IdempotencyKey, ct)) return Results.Ok();
        db.CalendlyWebhookEvents.Add(CalendlyWebhookEvent.Receive(envelope.IdempotencyKey, envelope.EventType, json, clock.UtcNow));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Ok(); }
        scheduler.EnqueueWebhook(db.Entry(db.CalendlyWebhookEvents.Local.Single(x => x.IdempotencyKey == envelope.IdempotencyKey)).Entity.Id);
        return Results.Accepted();
    }

    /// <summary>
    /// The athlete's display name for a session. Sessions are their own module and cannot see
    /// users, so the join lives here in the composition root, the same way the catalogue reader
    /// spans Packages and Athletes.
    /// <para>
    /// Falls back to the email address because <c>FullName</c> is null until an athlete completes
    /// their profile, and a session can exist before that — booking through this API requires a
    /// name, but a booking made on Calendly's own page does not. The contract promises a non-null
    /// athleteName, and an email identifies the athlete on a schedule card where a blank would not.
    /// </para>
    /// Null means no athlete row matched at all, which no code path produces; callers treat it as
    /// SESSION_NOT_FOUND rather than inventing a name for an orphaned session.
    /// </summary>
    private static Task<string?> AthleteName(Guid athleteProfileId, AppDbContext db, CancellationToken ct) =>
        (from profile in db.AthleteProfiles
         join user in db.Users on profile.UserId equals user.Id
         where profile.Id == athleteProfileId
         select user.FullName ?? user.Email).SingleOrDefaultAsync(ct);

    /// <summary>For each of these sessions a parent booked, that parent's name.</summary>
    private static async Task<Dictionary<Guid, string>> ParentBookersAsync(
        IReadOnlyList<Guid> sessionIds, AppDbContext db, CancellationToken ct)
    {
        if (sessionIds.Count == 0) return [];
        var rows = await (
            from change in db.SchedulingChanges.AsNoTracking()
            where sessionIds.Contains(change.SessionId) && change.Type == SchedulingChangeType.Booked
                && change.ChangedBy == SchedulingActor.Parent && change.InitiatedByUserId != null
            join user in db.Users.AsNoTracking() on change.InitiatedByUserId equals user.Id
            select new { change.SessionId, Name = user.FullName ?? user.Email })
            .ToListAsync(ct);
        return rows.GroupBy(x => x.SessionId).ToDictionary(g => g.Key, g => g.First().Name);
    }

    private static async Task<Session?> OwnedSession(Guid id, AppDbContext db, ClaimsPrincipal principal,
        CancellationToken ct, bool tracked = false)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return null;
        var query = tracked ? db.Sessions.AsQueryable() : db.Sessions.AsNoTracking();
        query = query.Where(x => x.Id == id && x.CoachId == coachId);
        if (principal.IsInRole(nameof(UserRole.Athlete)))
        {
            query = query.Where(x => db.AthleteProfiles.Any(a => a.Id == x.AthleteProfileId && a.UserId == userId));
            if (principal.ActingParentId() is null) query = query.Where(x => x.DeliveryType != DeliveryType.FollowUpCall);
        }
        return await query.SingleOrDefaultAsync(ct);
    }
}

public sealed record CalendarLinkResponse(string Path);

public sealed record MeetingLinkResponse(string? Url);

/// <summary>Log category for the scheduling endpoints, which are static.</summary>
public sealed class SchedulingEndpointsLog;
