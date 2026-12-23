namespace BeyondMovement.Modules.Athletes.Domain;

public enum LetterStatus
{
    /// <summary>Being written. The athlete can read and change it; it saves as they go.</summary>
    Draft,

    /// <summary>Sealed: the athlete cannot read or change it until it opens. The coach can read it.</summary>
    Sealed
}

/// <summary>
/// "Letter to my {year} self": a letter an athlete writes and seals, which opens for them at the
/// end of that year. One per athlete per year. Typed text, photos of a handwritten letter, or both.
/// <para>
/// When it opens is fixed at the moment it is sealed (<see cref="OpensAtUtc"/>), so a letter
/// sealed on the demo clock keeps its short countdown even after the demo clock is switched off.
/// </para>
/// </summary>
public sealed class Letter
{
    public const int MaxBodyLength = 20_000;
    public const int MaxPhotos = 5;
    public const int MaxPhotoKeyLength = 200;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public Guid AthleteUserId { get; private set; }

    /// <summary>The year the letter is written to, and the end of which it opens.</summary>
    public int Year { get; private set; }

    public string Body { get; private set; } = "";

    /// <summary>Storage keys of photos of a handwritten letter, in the order the athlete added them.</summary>
    public List<string> PhotoKeys { get; private set; } = [];

    public LetterStatus Status { get; private set; } = LetterStatus.Draft;
    public DateTime? SealedAtUtc { get; private set; }
    public DateTime? OpensAtUtc { get; private set; }

    /// <summary>Sealed on the demo clock: its countdown runs in hours rather than calendar months.</summary>
    public bool DemoClock { get; private set; }

    /// <summary>When the athlete first saw it open. The celebration plays only before this is set.</summary>
    public DateTime? FirstOpenedAtUtc { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public uint Version { get; private set; }

    private Letter() { }   // EF Core

    public static Letter Start(Guid coachId, Guid athleteUserId, int year, DateTime nowUtc) => new()
    {
        CoachId = coachId,
        AthleteUserId = athleteUserId,
        Year = year,
        CreatedAtUtc = nowUtc,
        UpdatedAtUtc = nowUtc
    };

    public bool IsSealed => Status == LetterStatus.Sealed;

    public bool IsEmpty => string.IsNullOrWhiteSpace(Body) && PhotoKeys.Count == 0;

    public bool IsOpen(DateTime nowUtc) => OpensAtUtc is { } opens && nowUtc >= opens;

    /// <summary>Saves what the athlete has written so far. A sealed letter cannot change.</summary>
    public void SaveDraft(string body, IReadOnlyList<string> photoKeys, DateTime nowUtc)
    {
        if (IsSealed) throw new InvalidOperationException("A sealed letter cannot be changed.");
        Body = body;
        PhotoKeys = [.. photoKeys];
        UpdatedAtUtc = nowUtc;
    }

    public void Seal(DateTime opensAtUtc, bool demoClock, DateTime nowUtc)
    {
        if (IsSealed) throw new InvalidOperationException("The letter is already sealed.");
        if (IsEmpty) throw new InvalidOperationException("An empty letter cannot be sealed.");
        Status = LetterStatus.Sealed;
        SealedAtUtc = nowUtc;
        OpensAtUtc = opensAtUtc;
        DemoClock = demoClock;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Idempotent: keeps the first time.</summary>
    public void MarkOpened(DateTime nowUtc) => FirstOpenedAtUtc ??= nowUtc;
}
