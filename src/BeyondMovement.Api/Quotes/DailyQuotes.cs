using BeyondMovement.Api.Dashboard;
using BeyondMovement.Infrastructure;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Quotes;

/// <summary>Where today's text came from.</summary>
public enum DailyQuoteSource
{
    /// <summary>The coach set this text for today.</summary>
    Scheduled,

    /// <summary>One of the coach's own quotes, from the rotation.</summary>
    Rotation,

    /// <summary>The coach has no quotes in the rotation; one of the app's own.</summary>
    BuiltIn
}

/// <param name="QuoteId">The coach's quote, so the Admin can edit it; null for a built-in one.</param>
/// <param name="Date">Today, in the coach's calendar.</param>
/// <param name="Answer">A riddle's answer: for the coach, never sent to athletes.</param>
public sealed record DailyQuote(
    Guid? QuoteId, string Text, string? Author, string? Answer, DateOnly Date, DailyQuoteSource Source);

/// <summary>
/// Decides the "Beyond Movement today" text: one per day, the same for every athlete of a coach,
/// and the one the coach sees on her own Home.
/// <list type="number">
/// <item>A quote the coach set for today. Several: the one she touched last.</item>
/// <item>Otherwise one of her undated quotes, taking turns day by day.</item>
/// <item>Otherwise one of the built-in athletes' quotes, taking turns the same way.</item>
/// </list>
/// "Today" is the coach's calendar day, so the card changes at her midnight.
/// </summary>
public sealed class DailyQuotes(AppDbContext db, IClock clock)
{
    // Directly attributed athlete statements, verified against official Paralympic and Team USA
    // editorial sources (paralympic.org news, usopc.org). Moved from the app so that the server
    // alone decides what everyone sees.
    public static readonly IReadOnlyList<(string Text, string Author)> BuiltIn =
    [
        new("My ability is greater than my disability.", "Isis Holt"),
        new("When you have determination to conquer like me, then you can do anything.", "Michael McKillop"),
        new("I work, I want and I believe. I am interested in what I can achieve.", "Iryna Bui"),
        new("Changes are not easy, but I am very optimistic and I am sure everything will be fine.", "Iryna Bui"),
        new("Despite barriers and problems we live without limits.", "Iryna Bui"),
        new("Sometimes I even cry to let the steam off.", "Iryna Bui"),
        new("Maybe not having any experience is also an advantage. I don’t know how to feel afraid.", "Yuyan Jiang"),
        new("I had to go with gold.", "Mallory Weggemann"),
        new("Just fricking go.", "Jamal Hill"),
        new("I’m proud to represent this sport.", "Amalia Pérez"),
        new("We can do anything.", "Amalia Pérez"),
        new("I will lift whatever it takes to win the gold medal.", "Abdelkareem Khattab"),
        new("So I’ll keep going.", "Amalia Pérez"),
        new("There, I will be back on top.", "Sherif Osman"),
        new("If Omar breaks my record, I will simply win the record back.", "Lê Văn Công"),
        new("I just reminded myself why I do this.", "Brenna Huckaby"),
        new("I just went and skied today and had fun.", "Tyler Walker"),
        new("It never gets tiring coming to Paralympic Games and crossing the line first.", "Jason Smyth"),
        new("My dream was to win the Paralympics.", "Daniel Martins"),
        new("Everybody expected me to win gold, but I still had to work hard.", "Esther Vergeer"),
        new("We all have the same goal. We all want to win.", "Jessica Long"),
        new("I pushed a lot from the beginning to the end.", "Heinrich Popow"),
        new("I am here in London competing, so I get lots of motivation from that.", "Bradley Snyder"),
        new("I love having a disability and I wouldn’t change it for the world.", "Dylan Alcott"),
        new("I could never have dreamed of having such a good year.", "Gordon Reid"),
        new("That, tonight, right there, was my destiny.", "Andy Lapthorne"),
        new("It is a huge achievement for me to be an African top wheelchair tennis player.", "Kgothatso Montjane"),
        new("We came here to win.", "Chris Ryan"),
        new("It’s the beginning of our story.", "Jonathan Hivernat"),
        new("My mental and physical health is above all medals I could ever win.", "Simone Biles"),
        new("Faith. Focus. Finish.", "Manteo Mitchell"),
        new("Nothing is standing in the way of their dreams except themselves.", "Brittni Mason")
    ];

    public async Task<DailyQuote> TodayAsync(Guid coachId, CancellationToken ct)
    {
        var zoneId = await db.Users.AsNoTracking()
            .Where(x => x.Id == coachId)
            .Select(x => x.TimeZone)
            .SingleOrDefaultAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), DashboardPeriods.Resolve(zoneId)));

        var scheduled = await db.Quotes.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.ShowOn == today)
            .OrderByDescending(x => x.UpdatedAtUtc).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (scheduled is not null)
            return new DailyQuote(scheduled.Id, scheduled.Text, scheduled.Author, scheduled.Answer, today, DailyQuoteSource.Scheduled);

        // Oldest first, so a new quote joins the end of the turn order.
        var rotation = db.Quotes.AsNoTracking().Where(x => x.CoachId == coachId && x.ShowOn == null);
        var count = await rotation.CountAsync(ct);
        if (count > 0)
        {
            var pick = await rotation
                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .Skip(today.DayNumber % count)
                .FirstOrDefaultAsync(ct);
            if (pick is not null)
                return new DailyQuote(pick.Id, pick.Text, pick.Author, pick.Answer, today, DailyQuoteSource.Rotation);
        }

        var builtIn = BuiltIn[today.DayNumber % BuiltIn.Count];
        return new DailyQuote(null, builtIn.Text, builtIn.Author, null, today, DailyQuoteSource.BuiltIn);
    }
}
