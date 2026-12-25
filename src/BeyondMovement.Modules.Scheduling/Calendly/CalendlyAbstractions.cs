using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.Modules.Scheduling.Calendly;

public sealed record CalendlyAccount(string UserUri, string OrganizationUri, string Name);
public sealed record CalendlyLocationOption(string Kind, string? Location);
public sealed record CalendlyEventType(string Uri, string Name, int DurationMinutes, bool Active,
    string SchedulingUri, IReadOnlyList<CalendlyLocationOption> Locations);
public sealed record CalendlySlot(DateTime StartUtc, string SchedulingUrl);
public sealed record CalendlyInvitee(string Uri, string EventUri, string EventTypeUri, string Email,
    string Name, DateTime StartUtc, DateTime EndUtc, string Status, string? Location,
    string? MeetingUrl, string? CancelUrl, string? RescheduleUrl, bool Rescheduled,
    string? OldInviteeUri, string? NewInviteeUri, string? LocationType = null);
public sealed record CreateCalendlyInvitee(string EventTypeUri, DateTime StartUtc, string Name,
    string Email, string TimeZone, string? LocationKind, string? Location);

public interface ICalendlyClient
{
    Task<CalendlyAccount> GetCurrentUserAsync(CancellationToken ct);
    Task<IReadOnlyList<CalendlyEventType>> GetEventTypesAsync(CancellationToken ct);

    /// <summary>
    /// The video meeting's join link for one scheduled event, or null when it has none (an
    /// in-person session, or a Zoom meeting Calendly has not finished creating).
    /// </summary>
    Task<string?> GetMeetingUrlAsync(string eventUri, CancellationToken ct) => Task.FromResult<string?>(null);
    Task<CalendlyEventType> GetEventTypeAsync(string eventTypeUri, CancellationToken ct);

    /// <summary>
    /// Drops any remembered copy of the event types, so the next read asks Calendly afresh: what
    /// the coach changed in Calendly a moment ago shows at once rather than within minutes.
    /// </summary>
    void ForgetEventTypes() { }
    Task<IReadOnlyList<CalendlySlot>> GetAvailableTimesAsync(string eventTypeUri, DateTime fromUtc, DateTime toUtc, CancellationToken ct);
    Task<CalendlyInvitee> CreateInviteeAsync(CreateCalendlyInvitee request, CancellationToken ct);
    Task CancelEventAsync(string eventUri, string? reason, CancellationToken ct);
    Task<IReadOnlyList<CalendlyInvitee>> GetScheduledInviteesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct);
}

public interface ICalendlyWebhookVerifier
{
    bool IsValid(string payload, string? signatureHeader, DateTime nowUtc);
}

public interface ICalendlyWebhookParser
{
    CalendlyWebhookEnvelope Parse(string json);
}

/// <param name="CancelerType">Calendly's <c>cancellation.canceler_type</c>: <c>invitee</c> or <c>host</c>.</param>
public sealed record CalendlyWebhookEnvelope(string EventType, string IdempotencyKey,
    CalendlyInvitee Invitee, string? CancellationReason, string? CancelerType = null);

public enum CalendlyFailureKind { Unavailable, RateLimited, Unauthorized, Forbidden, NotFound, Validation, MalformedResponse }
public sealed class CalendlyApiException(CalendlyFailureKind kind, string message,
    int? retryAfterSeconds = null, Exception? inner = null) : Exception(message, inner)
{
    public CalendlyFailureKind Kind { get; } = kind;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
