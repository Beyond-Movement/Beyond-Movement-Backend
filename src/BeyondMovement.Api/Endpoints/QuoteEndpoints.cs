using System.Security.Claims;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

public sealed record SaveQuoteRequest(string? Text, string? Author);

public sealed record QuoteResponse(
    Guid Id, string Text, string? Author, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

/// <summary>What an athlete's Home shows: one quote, without the coach's bookkeeping.</summary>
public sealed record AthleteQuoteResponse(string Text, string? Author);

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
/// The coach's quotes. The Admin writes them; the athlete's Home shows one at random.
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
            .WithSummary("Every quote the coach has written, newest first.")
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
                "optional, at most 100 characters; blank reads back as null.")
            .Produces<QuoteResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        quotes.MapPut("/{id:guid}", Edit)
            .WithName("UpdateQuote")
            .WithSummary("Rewrite a quote.")
            .WithDescription(
                "A full replacement: send text and author every time; an author left out is " +
                "cleared. Same validation as POST. Another coach's quote, or an unknown id, is " +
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

        app.MapGet("/api/v1/me/quote", Random)
            .WithTags("Quotes")
            .RequireAuthorization("AthleteOnly")
            .WithName("GetMyQuote")
            .WithSummary("One of the coach's quotes, picked at random.")
            .WithDescription(
                "For the athlete's Home. Each call may return a different quote. 204 with no " +
                "body when the coach has not written any - show nothing then.")
            .Produces<AthleteQuoteResponse>()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        return app;
    }

    private static QuoteResponse ToResponse(Quote x) =>
        new(x.Id, x.Text, x.Author, x.CreatedAtUtc, x.UpdatedAtUtc);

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

        var quote = Quote.Write(coachId, request.Text!, request.Author, clock.UtcNow);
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

        quote.Rewrite(request.Text!, request.Author, clock.UtcNow);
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

    private static async Task<IResult> Random(
        AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var mine = db.Quotes.AsNoTracking().Where(x => x.CoachId == coachId);
        var count = await mine.CountAsync(ct);
        if (count == 0) return Results.NoContent();

        var quote = await mine
            .OrderBy(x => x.Id)
            .Skip(System.Random.Shared.Next(count))
            .Select(x => new AthleteQuoteResponse(x.Text, x.Author))
            .FirstOrDefaultAsync(ct);

        // A quote deleted between the count and the read: show nothing rather than fail.
        return quote is null ? Results.NoContent() : Results.Ok(quote);
    }
}
