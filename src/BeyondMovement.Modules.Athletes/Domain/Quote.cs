namespace BeyondMovement.Modules.Athletes.Domain;

/// <summary>
/// A line the coach writes for their athletes' "Beyond Movement today" card: a quote, a riddle,
/// or any short text.
/// <para>
/// Belongs to the coach: an athlete only ever sees their own coach's quotes. Without
/// <see cref="ShowOn"/> it joins the rotation, which shows one quote a day, the same for every
/// athlete. With it, it is that day's text and appears on no other day.
/// </para>
/// </summary>
public sealed class Quote
{
    public const int MaxTextLength = 500;
    public const int MaxAuthorLength = 100;
    public const int MaxAnswerLength = 200;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CoachId { get; private set; }
    public string Text { get; private set; } = null!;

    /// <summary>Who said it. Optional; blank reads back as null.</summary>
    public string? Author { get; private set; }

    /// <summary>A riddle's answer, for the coach only: athletes never see it. Blank reads back as null.</summary>
    public string? Answer { get; private set; }

    /// <summary>The one day, in the coach's calendar, this text is shown. Null: in the rotation.</summary>
    public DateOnly? ShowOn { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private Quote() { }   // EF Core

    public static Quote Write(
        Guid coachId, string text, string? author, string? answer, DateOnly? showOn, DateTime nowUtc)
    {
        var quote = new Quote { CoachId = coachId, CreatedAtUtc = nowUtc };
        quote.Rewrite(text, author, answer, showOn, nowUtc);
        return quote;
    }

    public void Rewrite(string text, string? author, string? answer, DateOnly? showOn, DateTime nowUtc)
    {
        Text = text.Trim();
        Author = string.IsNullOrWhiteSpace(author) ? null : author.Trim();
        Answer = string.IsNullOrWhiteSpace(answer) ? null : answer.Trim();
        ShowOn = showOn;
        UpdatedAtUtc = nowUtc;
    }
}
