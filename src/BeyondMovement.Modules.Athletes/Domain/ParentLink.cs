namespace BeyondMovement.Modules.Athletes.Domain;

/// <summary>
/// A parent's access to one athlete. Many to many: a parent may have several children (siblings),
/// and a child several parents. Through it a parent books, requests observations and follow-up
/// calls, and pays for the child; it never opens the child's tasks or chat.
/// </summary>
public sealed class ParentLink
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }

    /// <summary>The parent's user account (role Parent).</summary>
    public Guid ParentUserId { get; private set; }

    public Guid AthleteProfileId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    private ParentLink() { }   // EF Core

    public static ParentLink Create(Guid coachId, Guid parentUserId, Guid athleteProfileId, DateTime nowUtc) => new()
    {
        CoachId = coachId,
        ParentUserId = parentUserId,
        AthleteProfileId = athleteProfileId,
        CreatedAtUtc = nowUtc
    };
}
