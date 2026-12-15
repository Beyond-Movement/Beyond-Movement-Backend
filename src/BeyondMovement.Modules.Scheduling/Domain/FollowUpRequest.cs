using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Scheduling.Domain;

/// <summary>
/// A parent asking the coach for their monthly follow-up call about their child: a 30-minute
/// online call, free, never on the day it is asked for. The coach accepts (a
/// <see cref="DeliveryType.FollowUpCall"/> session is made and linked through
/// <see cref="SessionId"/>) or declines; the parent may cancel while it is pending.
/// <para>
/// At most one a calendar month per child: a pending or accepted request for a month blocks
/// another for the same month; a declined or cancelled one does not.
/// </para>
/// </summary>
public sealed class FollowUpRequest
{
    public const int DurationMinutes = 30;
    public const int MaxNoteLength = 1000;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public Guid AthleteProfileId { get; private set; }

    /// <summary>The parent who asked.</summary>
    public Guid RequestedByUserId { get; private set; }

    /// <summary>When the parent would like the call; the coach may move it when accepting.</summary>
    public DateTime RequestedStartUtc { get; private set; }

    public string? Note { get; private set; }
    public FollowUpRequestStatus Status { get; private set; } = FollowUpRequestStatus.Pending;

    /// <summary>The call, once accepted. Null otherwise.</summary>
    public Guid? SessionId { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? ResolvedAtUtc { get; private set; }
    public Guid? ResolvedByUserId { get; private set; }
    public uint Version { get; private set; }

    private FollowUpRequest() { }   // EF Core

    public static FollowUpRequest Create(Guid coachId, Guid athleteProfileId, Guid parentUserId,
        DateTime requestedStartUtc, string? note, DateTime nowUtc) => new()
        {
            CoachId = coachId,
            AthleteProfileId = athleteProfileId,
            RequestedByUserId = parentUserId,
            RequestedStartUtc = DateTime.SpecifyKind(requestedStartUtc, DateTimeKind.Utc),
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };

    public static readonly Error NotPending = new(
        "FOLLOW_UP_REQUEST_NOT_PENDING", "This follow-up request has already been answered or cancelled.", 409);

    public Result Accept(Guid sessionId, DateTime startUtc, Guid byUserId, DateTime nowUtc)
    {
        if (Status != FollowUpRequestStatus.Pending) return Result.Failure(NotPending);
        RequestedStartUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        SessionId = sessionId;
        return Resolve(FollowUpRequestStatus.Accepted, byUserId, nowUtc);
    }

    public Result Decline(Guid byUserId, DateTime nowUtc) =>
        Status != FollowUpRequestStatus.Pending
            ? Result.Failure(NotPending)
            : Resolve(FollowUpRequestStatus.Declined, byUserId, nowUtc);

    public Result Cancel(Guid byUserId, DateTime nowUtc) =>
        Status != FollowUpRequestStatus.Pending
            ? Result.Failure(NotPending)
            : Resolve(FollowUpRequestStatus.Cancelled, byUserId, nowUtc);

    private Result Resolve(FollowUpRequestStatus status, Guid byUserId, DateTime nowUtc)
    {
        Status = status;
        ResolvedAtUtc = nowUtc;
        ResolvedByUserId = byUserId;
        UpdatedAtUtc = nowUtc;
        return Result.Success();
    }
}
