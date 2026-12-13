namespace BeyondMovement.Modules.Athletes.Domain;

/// <summary>
/// A message the coach puts in front of every one of her athletes for a while: it sits at the top
/// of their Home, above "Beyond Movement today", until <see cref="ExpiresAtUtc"/>.
/// <para>
/// The coach picks how long it stays; 24 hours unless she says otherwise. Ending it early sets the
/// expiry to now, so it stays in her history.
/// </para>
/// </summary>
public sealed class Announcement
{
    public const int MaxTextLength = 500;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(30);

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public string Text { get; private set; } = null!;
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    /// <summary>When it leaves the athletes' Home.</summary>
    public DateTime ExpiresAtUtc { get; private set; }

    private Announcement() { }   // EF Core

    public bool IsLive(DateTime nowUtc) => ExpiresAtUtc > nowUtc;

    public static Announcement Post(Guid coachId, string text, DateTime expiresAtUtc, DateTime nowUtc)
    {
        var announcement = new Announcement { CoachId = coachId, CreatedAtUtc = nowUtc };
        announcement.Revise(text, expiresAtUtc, nowUtc);
        return announcement;
    }

    public void Revise(string text, DateTime expiresAtUtc, DateTime nowUtc)
    {
        Text = text.Trim();
        ExpiresAtUtc = DateTime.SpecifyKind(expiresAtUtc.ToUniversalTime(), DateTimeKind.Utc);
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Takes it down now. Already over: nothing changes.</summary>
    public void End(DateTime nowUtc)
    {
        if (!IsLive(nowUtc)) return;
        ExpiresAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }
}
