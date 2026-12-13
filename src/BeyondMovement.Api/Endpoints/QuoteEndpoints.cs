using System.Security.Claims;
using BeyondMovement.Api.Quotes;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

/// <param name="ShowOn">The one day this text is shown (yyyy-MM-dd); null to put it in the rotation.</param>
public sealed record SaveQuoteRequest(string? Text, string? Author, DateOnly? ShowOn = null);

public sealed record QuoteResponse(
    Guid Id, string Text, string? Author, DateOnly? ShowOn, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

/// <summary>What an athlete's Home shows: today's text, without the coach's bookkeeping.</summary>
public sealed record AthleteQuoteResponse(string Text, string? Author);

/// <summary>What the coach's Home shows: today's text, and where it came from so she can change it.</summary>
public sealed record TodayQuoteResponse(Guid? QuoteId, string Text, string? Author, DateOnly Date, DailyQuoteSource Source);

public sealed class SaveQuoteRequestValidator : AbstractValidator<SaveQuoteRequest>
{
    public SaveQuoteRequestValidator()
    {
        RuleFor(x => x.Text)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Write the quote.")
            .MaximumLength(Quote.MaxTextLength);
        RuleFor(x => x.Author).MaximumLength(Quote.MaxAuthorLength);
    }
}

/// <summary>
/// The coach's quotes. The Admin writes them; every athlete's Home shows the same one each day
/// (see <see cref="DailyQuotes"/>).
/// </summary>
public static class QuoteEndpoints
{
    private const string ProblemJson = "application/problem+json";

    private static readonly Error QuoteNotFound =
        new(ApiErrorCodes.QuoteNotFound, "No such quote.", StatusCodes.Status404NotFound);

    public static IEndpointRouteBuilder MapQuoteEndpoints(this IEndpointRouteBuilder app)
    {
        var quotes = app.MapGroup("/api/v1/quotes")
            .WithTags("Quotes")
            .RequireAuthorization("AdminOnly");

        quotes.MapGet(string.Empty, List)
            .WithName("ListQuotes")
            .WithSummary("Every quote the coach has written, newest first, dated ones included.")
            .WithDescription(
                "A plain array, not paged - a coach keeps a handful of quotes. Newest first, " +
                "with the id breaking ties. An empty array when there are none.")
            .Produces<IReadOnlyList<QuoteResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        quotes.MapPost(string.Empty, Create)
            .WithName("CreateQuote")
            .WithSummary("Add a quote for the athletes' Home.")
            .WithDescription(
                "text is required, non-blank, trimmed, at most 500 characters. author is " +
                "optional, at most 100 characters; blank reads back as null. showOn (yyyy-MM-dd, " +
                "the coach's calendar) makes it that day's text and keeps it out of the rotation; " +
                "left out, the quote joins the rotation.")
            .Produces<QuoteResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        quotes.MapPut("/{id:guid}", Edit)
            .WithName("UpdateQuote")
            .WithSummary("Rewrite a quote.")
            .WithDescription(
                "A full replacement: send text, author and showOn every time; an author or showOn " +
                "left out is cleared. Same validation as POST. Another coach's quote, or an unknown id, is " +
                "404 QUOTE_NOT_FOUND.")
            .Produces<QuoteResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        quotes.MapDelete("/{id:guid}", Delete)
            .WithName("DeleteQuote")
            .WithSummary("Remove a quote for good.")
            .WithDescription("204 on success. An unknown id, or another coach's, is 404 QUOTE_NOT_FOUND.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        quotes.MapGet("/today", Today)
            .WithName("GetTodaysQuote")
            .WithSummary("The text every athlete's \"Beyond Movement today\" card shows today.")
            .WithDescription(
                "Exactly what GET /me/quote returns to each of the coach's athletes today, plus " +
                "where it came from: Scheduled (a quote dated today), Rotation (an undated quote, " +
                "one a day in turn) or BuiltIn (the coach has no undated quotes). quoteId is set " +
                "for the first two, so the coach can edit it; null for BuiltIn. date is today in " +
                "the coach's calendar.")
            .Produces<TodayQuoteResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        app.MapGet("/api/v1/me/quote", Mine)
            .WithTags("Quotes")
            .RequireAuthorization("AthleteOnly")
            .WithName("GetMyQuote")
            .WithSummary("Today's \"Beyond Movement today\" text.")
            .WithDescription(
                "For the athlete's Home. The same text for every athlete of the coach all day, " +
                "changing at the coach's midnight: a quote the coach dated today, else one of her " +
                "undated quotes in turn, else a built-in one. Always 200; earlier versions " +
                "answered 204 when the coach had no quotes, and still may be met by old apps.")
            .Produces<AthleteQuoteResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        return app;
    }

    private static QuoteResponse ToResponse(Quote x) =>
        new(x.Id, x.Text, x.Author, x.ShowOn, x.CreatedAtUtc, x.UpdatedAtUtc);

    private static async Task<IResult> List(
        AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var quotes = await db.Quotes.AsNoTracking()
            .Where(x => x.CoachId == coachId)
            .OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);

        return Results.Ok(quotes.Select(ToResponse).ToList());
    }

    private static async Task<IResult> Create(
        SaveQuoteRequest request, IValidator<SaveQuoteRequest> validator, AppDbContext db,
        IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var quote = Quote.Write(coachId, request.Text!, request.Author, request.ShowOn, clock.UtcNow);
        db.Quotes.Add(quote);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/v1/quotes/{quote.Id}", ToResponse(quote));
    }

    private static async Task<IResult> Edit(
        Guid id, SaveQuoteRequest request, IValidator<SaveQuoteRequest> validator,
        AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var quote = await db.Quotes.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (quote is null) return QuoteNotFound.ToProblem(http);

        quote.Rewrite(request.Text!, request.Author, request.ShowOn, clock.UtcNow);
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToResponse(quote));
    }

    private static async Task<IResult> Delete(
        Guid id, AppDbContext db, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var deleted = await db.Quotes
            .Where(x => x.Id == id && x.CoachId == coachId)
            .ExecuteDeleteAsync(ct);

        return deleted == 0 ? QuoteNotFound.ToProblem(http) : Results.NoContent();
    }

    private static async Task<IResult> Today(
        DailyQuotes daily, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var today = await daily.TodayAsync(coachId, ct);
        return Results.Ok(new TodayQuoteResponse(today.QuoteId, today.Text, today.Author, today.Date, today.Source));
    }

    private static async Task<IResult> Mine(
        DailyQuotes daily, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var today = await daily.TodayAsync(coachId, ct);
        return Results.Ok(new AthleteQuoteResponse(today.Text, today.Author));
    }
}
