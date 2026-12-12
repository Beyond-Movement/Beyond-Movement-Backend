namespace BeyondMovement.Modules.Athletes.Domain;

/// <summary>
/// A line of motivation the coach writes for their athletes. The athlete's Home shows one of
/// the coach's quotes, picked at random.
/// <para>
/// Belongs to the coach: an athlete only ever sees their own coach's quotes. Text plus an
/// optional author, nothing more — no schedule and no ordering, because the coach asked to
/// type quotes in and have one shown at random.
/// </para>
/// </summary>
public sealed class Quote
{
    public const int MaxTextLength = 500;
    public const int MaxAuthorLength = 100;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public string Text { get; private set; } = null!;

    /// <summary>Who said it. Optional; blank reads back as null.</summary>
    public string? Author { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private Quote() { }   // EF Core

    public static Quote Write(Guid coachId, string text, string? author, DateTime nowUtc)
    {
        var quote = new Quote { CoachId = coachId, CreatedAtUtc = nowUtc };
        quote.Rewrite(text, author, nowUtc);
        return quote;
    }

    public void Rewrite(string text, string? author, DateTime nowUtc)
    {
        Text = text.Trim();
        Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        UpdatedAtUtc = nowUtc;
    }
}
