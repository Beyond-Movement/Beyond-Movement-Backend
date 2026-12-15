namespace BeyondMovement.Modules.Finance.Domain;

/// <summary>
/// The money the coach had before she started keeping her finances in the app. Added to the
/// <b>All Time</b> total only: a week, a month or a year counts only what happened in it.
/// One per coach.
/// </summary>
public sealed class OpeningBalance
{
    public Guid CoachId { get; private set; }

    /// <summary>In piastres, like every amount; may be negative (money owed at the start).</summary>
    public long AmountMinor { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    private OpeningBalance() { }   // EF Core

    public static OpeningBalance Create(Guid coachId, long amountMinor, DateTime nowUtc) =>
        new() { CoachId = coachId, AmountMinor = amountMinor, UpdatedAtUtc = nowUtc };

    public void Set(long amountMinor, DateTime nowUtc)
    {
        AmountMinor = amountMinor;
        UpdatedAtUtc = nowUtc;
    }
}
