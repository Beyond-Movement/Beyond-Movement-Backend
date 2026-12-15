namespace BeyondMovement.Modules.Scheduling.Domain;

/// <summary>Who made a booking change. Travels as its name.</summary>
public enum SchedulingActor
{
    /// <summary>Not knowable: found by reconciliation, or recorded before this was tracked.</summary>
    Unknown,
    Athlete,
    Coach,

    /// <summary>A parent, acting for their child.</summary>
    Parent
}

public sealed class SchedulingChange
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid SessionId { get; private set; }
    public SchedulingChangeType Type { get; private set; }
    public string DedupKey { get; private set; } = null!;
    public DateTime OccurredAtUtc { get; private set; }
    public DateTime? PublishedAtUtc { get; private set; }

    /// <summary>
    /// The user who made the change through this API — the athlete who booked, the person who
    /// cancelled — or null when it arrived from Calendly. Notifications skip this person: nobody
    /// needs telling about the cancellation they just made.
    /// </summary>
    public Guid? InitiatedByUserId { get; private set; }

    /// <summary>
    /// Who made the change. The athlete's own cancellations and reschedules are what the coach's
    /// counters count; the coach's never are.
    /// </summary>
    public SchedulingActor ChangedBy { get; private set; }

    /// <summary>
    /// True when made in the app. False when it arrived from Calendly — a link in Calendly's own
    /// email, which the app's 24-hour rule cannot reach.
    /// </summary>
    public bool ViaApp { get; private set; }

    /// <summary>Made within 24 hours of the start of the session it changed.</summary>
    public bool Late { get; private set; }

    private SchedulingChange() { }
    public static SchedulingChange Record(Guid sessionId, SchedulingChangeType type, string providerIdentity, DateTime nowUtc,
        Guid? initiatedByUserId = null, SchedulingActor changedBy = SchedulingActor.Unknown, bool viaApp = false,
        bool late = false) => new()
    { SessionId = sessionId, Type = type, DedupKey = $"session:{sessionId}:{type}:{providerIdentity}", OccurredAtUtc = nowUtc,
      InitiatedByUserId = initiatedByUserId, ChangedBy = changedBy, ViaApp = viaApp, Late = late };
    public void MarkPublished(DateTime nowUtc) => PublishedAtUtc = nowUtc;

    /// <summary>
    /// The same change arrived twice — Calendly's webhook first, then this API's own booking call
    /// — and the second knows who made it. Only an unpublished change can still be attributed.
    /// </summary>
    public void AttributeTo(Guid userId, SchedulingActor changedBy = SchedulingActor.Unknown)
    {
        if (PublishedAtUtc is not null) return;
        InitiatedByUserId ??= userId;
        if (ChangedBy == SchedulingActor.Unknown) ChangedBy = changedBy;
        ViaApp = true;
    }
}

public sealed class CalendlyUnmatchedBooking
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public string CalendlyEventUri { get; private set; } = null!;
    public string CalendlyInviteeUri { get; private set; } = null!;
    public string CalendlyEventTypeUri { get; private set; } = null!;
    public string InviteeEmail { get; private set; } = null!;
    public string Reason { get; private set; } = null!;
    public DateTime DiscoveredAtUtc { get; private set; }
    public DateTime? ResolvedAtUtc { get; private set; }
    public Guid? AssignedAthleteProfileId { get; private set; }
    private CalendlyUnmatchedBooking() { }
    public static CalendlyUnmatchedBooking Record(string eventUri, string inviteeUri, string eventTypeUri,
        string email, string reason, DateTime nowUtc) => new()
    { CalendlyEventUri = eventUri, CalendlyInviteeUri = inviteeUri, CalendlyEventTypeUri = eventTypeUri,
      InviteeEmail = email.ToLowerInvariant(), Reason = reason, DiscoveredAtUtc = nowUtc };
    public void Resolve(Guid athleteProfileId, DateTime nowUtc) { AssignedAthleteProfileId = athleteProfileId; ResolvedAtUtc = nowUtc; }
}

public sealed class CalendlyReconciliationRun
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public DateTime StartedAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public int RemoteCount { get; private set; }
    public int CreatedCount { get; private set; }
    public int UpdatedCount { get; private set; }
    public int CancelledCount { get; private set; }
    public int FlaggedCount { get; private set; }
    public string? Error { get; private set; }
    private CalendlyReconciliationRun() { }
    public static CalendlyReconciliationRun Start(DateTime nowUtc) => new() { StartedAtUtc = nowUtc };
    public void Complete(DateTime nowUtc, int remote, int created, int updated, int cancelled, int flagged)
    { CompletedAtUtc = nowUtc; RemoteCount = remote; CreatedCount = created; UpdatedCount = updated; CancelledCount = cancelled; FlaggedCount = flagged; }
    public void Fail(DateTime nowUtc, string error) { CompletedAtUtc = nowUtc; Error = error[..Math.Min(error.Length, 1000)]; }
}
