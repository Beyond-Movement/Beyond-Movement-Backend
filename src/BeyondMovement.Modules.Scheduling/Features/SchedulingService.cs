using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Scheduling.Persistence;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Modules.Scheduling.Features;

public sealed class SchedulingService(
    ISchedulingDbContext db, ICalendlyClient calendly, BookingLinkCatalogue links, IClock clock)
{

    public async Task<Result<IReadOnlyList<BookableSessionType>>> GetBookableTypesAsync(CancellationToken ct)
    {
        if (!links.Configured) return Result<IReadOnlyList<BookableSessionType>>.Failure(SchedulingErrors.CalendlyUnavailable);
        try
        {
            var types = await calendly.GetEventTypesAsync(ct);
            var known = await links.AllAsync(ct);
            return Result<IReadOnlyList<BookableSessionType>>.Success(types
                .Select(x => (Type: x, Mapping: known.FirstOrDefault(k => BookingLinkCatalogue.SameUri(k.Uri, x.Uri))))
                .Where(x => x.Type.Active && x.Mapping is { ShowInApp: true })
                .Select(x => new BookableSessionType(Id(x.Type.Uri), x.Type.Name, x.Type.DurationMinutes,
                    x.Mapping!.DeliveryType, x.Type.Locations.Select(l => new BookableLocation(l.Kind, l.Location)).ToArray()))
                .ToArray());
        }
        catch (CalendlyApiException ex) { return Result<IReadOnlyList<BookableSessionType>>.Failure(MapFailure(ex)); }
    }

    /// <summary>How far ahead of now an availability window has to start for Calendly to accept it.</summary>
    public static readonly TimeSpan AvailabilityLead = TimeSpan.FromMinutes(1);

    public async Task<Result<IReadOnlyList<AvailableSlot>>> GetAvailabilityAsync(
        string eventTypeId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var mapping = await links.FindBookableByIdAsync(eventTypeId, ct);
        if (mapping is null) return Result<IReadOnlyList<AvailableSlot>>.Failure(SchedulingErrors.EventTypeInvalid);
        var now = clock.UtcNow;
        if (fromUtc.Kind != DateTimeKind.Utc || toUtc.Kind != DateTimeKind.Utc || fromUtc >= toUtc || toUtc <= now
            || toUtc - fromUtc > TimeSpan.FromDays(SchedulingErrors.MaxAvailabilityDays))
            return Result<IReadOnlyList<AvailableSlot>>.Failure(SchedulingErrors.AvailabilityRangeInvalid);

        // A window that has already begun - this week, asked for from its first day, or from a
        // moment the app fixed a few seconds or minutes ago - is answered from now. Refusing it
        // made the athlete's screen show an error straight after a successful booking.
        //
        // From a minute ahead, not from now: Calendly refuses a start_time that is not in the
        // future, and "now" is already in the past by the time the request reaches it. That
        // refusal came back as "That time is no longer available" on the slots list.
        var earliest = now.Add(AvailabilityLead);
        if (fromUtc < earliest) fromUtc = earliest;
        if (toUtc <= fromUtc) return Result<IReadOnlyList<AvailableSlot>>.Success([]);
        try
        {
            // Independent calls, made together: the athlete waits for the slower of the two
            // rather than both in turn, which was most of the lag when browsing weeks.
            var eventTypeTask = calendly.GetEventTypeAsync(mapping.Uri, ct);
            var slotsTask = calendly.GetAvailableTimesAsync(mapping.Uri, fromUtc, toUtc, ct);
            await Task.WhenAll(eventTypeTask, slotsTask);
            var eventType = await eventTypeTask;
            var slots = await slotsTask;
            return Result<IReadOnlyList<AvailableSlot>>.Success(slots
                .Select(x => new AvailableSlot(x.StartUtc, x.StartUtc.AddMinutes(eventType.DurationMinutes))).ToArray());
        }
        catch (CalendlyApiException ex) { return Result<IReadOnlyList<AvailableSlot>>.Failure(MapFailure(ex)); }
    }

    public async Task<Result<SessionResponse>> BookAsync(Guid coachId, Guid athleteProfileId,
        string athleteName, string athleteEmail, string idempotencyKey,
        BookSessionRequest request, Guid? initiatedByUserId, CancellationToken ct,
        SchedulingActor bookedBy = SchedulingActor.Athlete)
    {
        var mapping = await links.FindBookableByIdAsync(request.EventTypeId, ct);
        if (mapping is null) return Result<SessionResponse>.Failure(SchedulingErrors.EventTypeInvalid);
        if (request.StartUtc.Kind != DateTimeKind.Utc || request.StartUtc <= clock.UtcNow)
            return Result<SessionResponse>.Failure(SchedulingErrors.SlotUnavailable);
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZone); }
        catch (TimeZoneNotFoundException) { return Result<SessionResponse>.Failure(SchedulingErrors.TimeZoneInvalid); }
        catch (InvalidTimeZoneException) { return Result<SessionResponse>.Failure(SchedulingErrors.TimeZoneInvalid); }

        var key = idempotencyKey.Trim();
        var prior = await db.BookingOperations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AthleteProfileId == athleteProfileId && x.IdempotencyKey == key, ct);
        if (prior?.SessionId is { } priorSessionId)
        {
            var priorSession = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == priorSessionId, ct);
            if (priorSession is not null) return Result<SessionResponse>.Success(priorSession.ToResponse(athleteName));
        }
        if (prior is not null) return Result<SessionResponse>.Failure(SchedulingErrors.BookingInProgress);

        try
        {
            var eventType = await calendly.GetEventTypeAsync(mapping.Uri, ct);
            var locationFailure = ValidateLocation(eventType, request);
            if (locationFailure is not null) return Result<SessionResponse>.Failure(locationFailure);
            // No separate "is it still free?" call first: Calendly refuses a time that is not an
            // open slot when the booking is made, which comes back as SLOT_UNAVAILABLE below.
            // Asking twice was a whole extra round trip on every booking (bug sheet #28).

            var operation = BookingOperation.Begin(athleteProfileId, key, clock.UtcNow);
            db.BookingOperations.Add(operation);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Result<SessionResponse>.Failure(SchedulingErrors.BookingInProgress); }

            var created = await calendly.CreateInviteeAsync(new(mapping.Uri, request.StartUtc, athleteName,
                athleteEmail, request.TimeZone, request.LocationKind, LocationValue(eventType, request.LocationKind, request.Location)), ct);
            var data = Map(created, mapping.DeliveryType);
            var existing = await db.Sessions.FirstOrDefaultAsync(x =>
                x.CalendlyEventUri == created.EventUri || x.CalendlyInviteeUri == created.Uri, ct);
            if (existing is null)
            {
                existing = Session.Create(coachId, athleteProfileId, data, clock.UtcNow);
                db.Sessions.Add(existing);
            }
            else existing.Synchronize(data, clock.UtcNow);
            operation?.Complete(existing.Id, clock.UtcNow);
            await RecordChangeAsync(existing.Id, SchedulingChangeType.Booked, created.Uri, ct, initiatedByUserId,
                bookedBy, viaApp: true);
            await db.SaveChangesAsync(ct);
            return Result<SessionResponse>.Success(existing.ToResponse(athleteName));
        }
        catch (CalendlyApiException ex)
        {
            var operation = await db.BookingOperations.SingleOrDefaultAsync(x =>
                x.AthleteProfileId == athleteProfileId && x.IdempotencyKey == key && x.SessionId == null, ct);
            if (operation is not null) { db.BookingOperations.Remove(operation); await db.SaveChangesAsync(ct); }
            return Result<SessionResponse>.Failure(MapFailure(ex));
        }
    }

    public async Task<Result> CancelAsync(Session session, string? reason, Guid? initiatedByUserId, CancellationToken ct,
        SchedulingActor changedBy = SchedulingActor.Unknown)
    {
        if (session.Status == SessionStatus.Cancelled) return Result.Success();

        // A session that has already been resolved has consumed what it consumed, and the
        // platform never reverses that silently. Refusing here is what stops the Admin from
        // cancelling in Calendly and then finding the balance unchanged with no explanation.
        if (session.Status == SessionStatus.Attended) return Result.Failure(SchedulingErrors.SessionAlreadyAttended);
        if (session.Status == SessionStatus.NoShow) return Result.Failure(SchedulingErrors.SessionAlreadyResolved);

        // An Observation was recorded here and never existed in Calendly, so there is nothing to
        // cancel there and the local cancellation is the whole operation.
        if (session.CalendlyEventUri is { } eventUri)
        {
            try { await calendly.CancelEventAsync(eventUri, reason, ct); }
            catch (CalendlyApiException ex) { return Result.Failure(MapFailure(ex)); }
        }

        var late = IsLate(session.ScheduledStartUtc, clock.UtcNow);
        session.Cancel(clock.UtcNow, reason);

        // The dedup key is normally the Calendly invitee uri, which is what makes a replayed
        // webhook idempotent. A locally created session has none; its own id is unique and
        // serves the same purpose.
        await RecordChangeAsync(session.Id, SchedulingChangeType.Cancelled,
            session.CalendlyInviteeUri ?? session.Id.ToString(), ct, initiatedByUserId, changedBy, viaApp: true, late: late);
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<SchedulingChangeType> UpsertAsync(Guid coachId, Guid athleteProfileId,
        CalendlyInvitee invitee, CancellationToken ct)
    {
        var mapping = await links.FindByUriAsync(invitee.EventTypeUri, ct)
            ?? throw new UnmatchedCalendlyEventTypeException(invitee.EventTypeUri);
        var delivery = mapping.DeliveryType;
        var data = Map(invitee, delivery);
        var session = await db.Sessions.FirstOrDefaultAsync(x =>
            x.CalendlyInviteeUri == invitee.Uri || x.CalendlyEventUri == invitee.EventUri ||
            (invitee.OldInviteeUri != null && x.CalendlyInviteeUri == invitee.OldInviteeUri), ct);
        if (session is null)
        {
            session = Session.Create(coachId, athleteProfileId, data, clock.UtcNow);
            db.Sessions.Add(session);
            await RecordChangeAsync(session.Id, SchedulingChangeType.Booked, invitee.Uri, ct);
            await db.SaveChangesAsync(ct);
            return SchedulingChangeType.Booked;
        }
        var previousStart = session.ScheduledStartUtc;
        var change = session.Synchronize(data, clock.UtcNow);

        // A new time arriving from Calendly was chosen on Calendly's own reschedule page: the
        // invitee's link, so the athlete, outside the app. (The app reschedules through its own
        // endpoint, which records its change first, so this key then already exists.)
        if (change == SchedulingChangeType.Rescheduled)
            await RecordChangeAsync(session.Id, change, invitee.Uri, ct, changedBy: SchedulingActor.Athlete,
                late: IsLate(previousStart, clock.UtcNow));
        else
            await RecordChangeAsync(session.Id, change, invitee.Uri, ct);
        await db.SaveChangesAsync(ct);
        return change;
    }

    private static string Id(string uri) => uri.TrimEnd('/').Split('/').Last();
    // The configured type is only the link's default: where the session actually is decides.
    private static CalendlySessionData Map(CalendlyInvitee x, DeliveryType delivery) => new(
        x.EventUri, x.Uri, x.EventTypeUri, x.StartUtc, x.EndUtc, CalendlyLocations.DeliveryFor(x.LocationType, delivery), x.Location,
        x.MeetingUrl, x.CancelUrl, x.RescheduleUrl);

    /// <summary>
    /// The location text sent to Calendly: what the athlete typed, or else the address Nanno set
    /// on the link. Calendly requires it for an in-person booking even when it is the link's own.
    /// </summary>
    private static string? LocationValue(CalendlyEventType type, string? kind, string? typed) =>
        !string.IsNullOrWhiteSpace(typed) ? typed
        : kind is null ? null
        : type.Locations.FirstOrDefault(x => string.Equals(x.Kind, kind, StringComparison.OrdinalIgnoreCase))?.Location;

    private static Error? ValidateLocation(CalendlyEventType type, BookSessionRequest request)
    {
        if (type.Locations.Count == 0)
            return request.LocationKind is null ? null : SchedulingErrors.LocationInvalid;
        if (string.IsNullOrWhiteSpace(request.LocationKind)) return SchedulingErrors.LocationRequired;
        // First match, not Single: a link may list two addresses of the same kind.
        var option = type.Locations.FirstOrDefault(x => string.Equals(x.Kind, request.LocationKind, StringComparison.OrdinalIgnoreCase));
        if (option is null) return SchedulingErrors.LocationInvalid;
        return CalendlyLocations.NeedsValue(option) && string.IsNullOrWhiteSpace(request.Location)
            ? SchedulingErrors.LocationRequired : null;
    }

    private static Error MapFailure(CalendlyApiException ex) => ex.Kind switch
    {
        CalendlyFailureKind.NotFound or CalendlyFailureKind.Validation => SchedulingErrors.SlotUnavailable,
        CalendlyFailureKind.RateLimited => SchedulingErrors.CalendlyRateLimited(ex.RetryAfterSeconds),
        _ => SchedulingErrors.CalendlyUnavailable
    };

    private async Task<SchedulingChange?> RecordChangeAsync(Guid sessionId, SchedulingChangeType type, string providerIdentity,
        CancellationToken ct, Guid? initiatedByUserId = null, SchedulingActor changedBy = SchedulingActor.Unknown,
        bool viaApp = false, bool late = false)
    {
        var key = $"session:{sessionId}:{type}:{providerIdentity}";
        var existing = await db.SchedulingChanges.SingleOrDefaultAsync(x => x.DedupKey == key, ct)
            ?? db.SchedulingChanges.Local.FirstOrDefault(x => x.DedupKey == key);
        if (existing is null)
        {
            var change = SchedulingChange.Record(sessionId, type, providerIdentity, clock.UtcNow, initiatedByUserId,
                changedBy, viaApp, late);
            db.SchedulingChanges.Add(change);
            return change;
        }
        if (initiatedByUserId is { } initiator) existing.AttributeTo(initiator, changedBy);
        return null;
    }

    /// <summary>Within 24 hours of the start of the session being changed.</summary>
    public static bool IsLate(DateTime sessionStartUtc, DateTime nowUtc) =>
        nowUtc > sessionStartUtc - SessionMapping.AthleteChangeCutoff;

    /// <summary>
    /// Moves a session to a new time, in the app. Calendly has no "reschedule" call, so this is the
    /// two halves made safe: <b>book the new time first, then cancel the old one</b>. If the old
    /// one cannot be cancelled, the new booking is cancelled again and nothing has changed — the
    /// athlete is never left without their session, and never with two.
    /// <para>
    /// The old session becomes Cancelled with the reason "Rescheduled"; the new one carries a
    /// Rescheduled change, which is what notifies and what the counters count. A retry with the
    /// same idempotency key returns the session the first attempt made.
    /// </para>
    /// </summary>
    public async Task<Result<SessionResponse>> RescheduleAsync(Session session, string athleteName, string athleteEmail,
        string idempotencyKey, RescheduleSessionRequest request, Guid initiatedByUserId, SchedulingActor changedBy,
        CancellationToken ct)
    {
        if (!links.Configured) return Result<SessionResponse>.Failure(SchedulingErrors.CalendlyUnavailable);

        var key = idempotencyKey.Trim();
        var prior = await db.BookingOperations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.AthleteProfileId == session.AthleteProfileId && x.IdempotencyKey == key, ct);
        if (prior?.SessionId is { } priorSessionId)
        {
            var priorSession = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == priorSessionId, ct);
            if (priorSession is not null) return Result<SessionResponse>.Success(priorSession.ToResponse(athleteName));
        }
        if (prior is not null) return Result<SessionResponse>.Failure(SchedulingErrors.BookingInProgress);

        if (session.Status != SessionStatus.Scheduled || session.CalendlyEventUri is null || session.CalendlyEventTypeUri is null)
            return Result<SessionResponse>.Failure(SchedulingErrors.SessionNotReschedulable);
        var mapping = await links.FindByUriAsync(session.CalendlyEventTypeUri, ct);
        if (mapping is null) return Result<SessionResponse>.Failure(SchedulingErrors.SessionNotReschedulable);
        if (request.StartUtc.Kind != DateTimeKind.Utc || request.StartUtc <= clock.UtcNow
            || request.StartUtc == session.ScheduledStartUtc)
            return Result<SessionResponse>.Failure(SchedulingErrors.SlotUnavailable);
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZone); }
        catch (TimeZoneNotFoundException) { return Result<SessionResponse>.Failure(SchedulingErrors.TimeZoneInvalid); }
        catch (InvalidTimeZoneException) { return Result<SessionResponse>.Failure(SchedulingErrors.TimeZoneInvalid); }

        BookingOperation? operation = null;
        CalendlyInvitee? created = null;
        try
        {
            var eventType = await calendly.GetEventTypeAsync(mapping.Uri, ct);
            var locationFailure = ValidateLocation(eventType, new BookSessionRequest(
                Id(mapping.Uri), request.StartUtc, request.TimeZone, request.LocationKind, request.Location));
            if (locationFailure is not null) return Result<SessionResponse>.Failure(locationFailure);
            // No separate "is it still free?" call first: Calendly refuses a time that is not an
            // open slot when the booking is made, which comes back as SLOT_UNAVAILABLE below.
            // Asking twice was a whole extra round trip on every booking (bug sheet #28).

            operation = BookingOperation.Begin(session.AthleteProfileId, key, clock.UtcNow);
            db.BookingOperations.Add(operation);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Result<SessionResponse>.Failure(SchedulingErrors.BookingInProgress); }

            // 1. The new time. Until this succeeds nothing has changed anywhere.
            created = await calendly.CreateInviteeAsync(new(mapping.Uri, request.StartUtc, athleteName, athleteEmail,
                request.TimeZone, request.LocationKind, LocationValue(eventType, request.LocationKind, request.Location)), ct);

            // 2. The old time. If Calendly refuses, undo step 1 rather than leave two bookings.
            await calendly.CancelEventAsync(session.CalendlyEventUri,
                $"Rescheduled in the app to {request.StartUtc:yyyy-MM-dd HH:mm} UTC", ct);
        }
        catch (CalendlyApiException ex)
        {
            if (created is not null)
            {
                try { await calendly.CancelEventAsync(created.EventUri, "Reschedule could not be completed", CancellationToken.None); }
                catch (CalendlyApiException) { /* reconciliation will find and flag the stray booking */ }
            }
            if (operation is not null)
            {
                db.BookingOperations.Remove(operation);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            return Result<SessionResponse>.Failure(MapFailure(ex));
        }

        var now = clock.UtcNow;
        var late = IsLate(session.ScheduledStartUtc, now);
        var moved = Session.Create(session.CoachId, session.AthleteProfileId, Map(created, mapping.DeliveryType), now);
        db.Sessions.Add(moved);
        session.Cancel(now, "Rescheduled");
        operation!.Complete(moved.Id, now);

        // The booking itself is not news - the reschedule is. Recording it already published keeps
        // Calendly's webhook for the new invitee from announcing a "new booking" on top.
        var booked = await RecordChangeAsync(moved.Id, SchedulingChangeType.Booked, created.Uri, CancellationToken.None,
            initiatedByUserId, changedBy, viaApp: true);
        booked?.MarkPublished(now);
        await RecordChangeAsync(moved.Id, SchedulingChangeType.Rescheduled, created.Uri, CancellationToken.None,
            initiatedByUserId, changedBy, viaApp: true, late: late);

        await db.SaveChangesAsync(CancellationToken.None);
        return Result<SessionResponse>.Success(moved.ToResponse(athleteName));
    }
}

public sealed class UnmatchedCalendlyEventTypeException(string eventTypeUri)
    : Exception($"Calendly event type is not mapped: {eventTypeUri}");
