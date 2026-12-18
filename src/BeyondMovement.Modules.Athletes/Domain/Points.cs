namespace BeyondMovement.Modules.Athletes.Domain;

/// <summary>Why an athlete earned points. Stored as a string; adding a value is not a migration hazard.</summary>
public enum PointsReason
{
    /// <summary>Replied to "Beyond Movement Today" on the day.</summary>
    TodayReply,

    /// <summary>A session marked attended.</summary>
    SessionAttended,

    /// <summary>The 12th or 20th attended session of a block of 20.</summary>
    SessionMilestone,

    /// <summary>Replied to "Beyond Movement Today" on enough days of a month.</summary>
    MonthlyReplies,

    /// <summary>The coach gave them, with her own reason.</summary>
    CoachAward
}

/// <summary>
/// One line of an athlete's points history. The balance is the sum of these lines; nothing else
/// holds a total, so the history and the balance can never disagree.
/// <para>
/// <see cref="SourceKey"/> names what earned the line ("today:2026-12-18", "session:{id}",
/// "milestone:12:12", "monthly:2026-12", "award:{id}") and is unique per athlete, so whatever retries
/// or races happen, the same thing never pays twice.
/// </para>
/// </summary>
public sealed class PointsEntry
{
    public const int MaxNoteLength = 300;
    public const int MaxSourceKeyLength = 80;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public Guid AthleteUserId { get; private set; }
    public int Points { get; private set; }
    public PointsReason Reason { get; private set; }
    public string SourceKey { get; private set; } = null!;

    /// <summary>The coach's own words for an award; null for everything the app awards itself.</summary>
    public string? Note { get; private set; }

    /// <summary>The coach who gave an award; null for the app's own lines.</summary>
    public Guid? AwardedByUserId { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    private PointsEntry() { }   // EF Core

    public static PointsEntry Earn(
        Guid coachId, Guid athleteUserId, int points, PointsReason reason, string sourceKey,
        DateTime nowUtc, string? note = null, Guid? awardedByUserId = null)
    {
        if (points <= 0) throw new ArgumentOutOfRangeException(nameof(points), points, "Points are always earned, never taken.");
        return new PointsEntry
        {
            CoachId = coachId,
            AthleteUserId = athleteUserId,
            Points = points,
            Reason = reason,
            SourceKey = sourceKey,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            AwardedByUserId = awardedByUserId,
            CreatedAtUtc = nowUtc
        };
    }
}

/// <summary>
/// An athlete's answer to one day's "Beyond Movement Today". Only the coach reads it. One per
/// athlete per day, written and edited on that day only (the coach's calendar).
/// </summary>
public sealed class TodayReply
{
    public const int MaxTextLength = 1000;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public Guid AthleteUserId { get; private set; }

    /// <summary>The day, in the coach's calendar.</summary>
    public DateOnly Date { get; private set; }

    /// <summary>The day's text as the athlete saw it, kept in case the coach edits it later.</summary>
    public string TodayText { get; private set; } = null!;

    public string Text { get; private set; } = null!;
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private TodayReply() { }   // EF Core

    public static TodayReply Write(
        Guid coachId, Guid athleteUserId, DateOnly date, string todayText, string text, DateTime nowUtc) =>
        new()
        {
            CoachId = coachId,
            AthleteUserId = athleteUserId,
            Date = date,
            TodayText = todayText,
            Text = text.Trim(),
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };

    public void Edit(string text, DateTime nowUtc)
    {
        Text = text.Trim();
        UpdatedAtUtc = nowUtc;
    }
}

/// <summary>Something the coach offers in the points shop, at a price in points.</summary>
public sealed class ShopItem
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxPoints = 1_000_000;

    /// <summary>Every image key starts with this; the storage policy allows writes under it.</summary>
    public const string ImageKeyPrefix = "shop-items/";

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public string Name { get; private set; } = null!;
    public string? Description { get; private set; }
    public int Points { get; private set; }

    /// <summary>The verified image's storage key, or null for an item without a picture.</summary>
    public string? ImageKey { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private ShopItem() { }   // EF Core

    public static ShopItem Create(Guid coachId, string name, string? description, int points, string? imageKey, DateTime nowUtc)
    {
        var item = new ShopItem { CoachId = coachId, CreatedAtUtc = nowUtc };
        item.Update(name, description, points, imageKey, nowUtc);
        return item;
    }

    public void Update(string name, string? description, int points, string? imageKey, DateTime nowUtc)
    {
        Name = name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        Points = points;
        ImageKey = imageKey;
        UpdatedAtUtc = nowUtc;
    }
}
