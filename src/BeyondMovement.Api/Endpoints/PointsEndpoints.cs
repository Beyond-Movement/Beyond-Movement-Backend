using System.Security.Claims;
using BeyondMovement.Api.Parents;
using BeyondMovement.Api.Points;
using BeyondMovement.Api.Quotes;
using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Api.Endpoints;

// ---------------------------------------------------------------- contracts

public sealed record PointsRulesResponse(IReadOnlyList<PointsRule> Rules);

public sealed record TodayReplyResponse(Guid Id, string Text, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

/// <param name="Date">Today, in the coach's calendar: replies are for this day only.</param>
/// <param name="Reply">The athlete's own reply today, or null.</param>
/// <param name="ReplyPoints">What the first reply of the day earns.</param>
public sealed record MyTodayResponse(DateOnly Date, string Text, string? Author, TodayReplyResponse? Reply, int ReplyPoints);

public sealed record SaveTodayReplyRequest(string? Text);

/// <param name="PointsEarned">20 for the day's first reply, 0 for an edit.</param>
public sealed record TodayReplySavedResponse(TodayReplyResponse Reply, int PointsEarned, int Balance);

/// <param name="Enabled">
/// False while points are tried by a few athletes first and this athlete is not one of them: the
/// app shows no points screens or reply button. True for everyone once points launch.
/// </param>
/// <param name="CurrentStreak">Days in a row replying to Beyond Movement Today, up to today (or yesterday when today has no reply yet).</param>
/// <param name="RepliesThisMonth">Days replied this month, towards the monthly bonus.</param>
public sealed record MyPointsResponse(int Balance, bool Enabled, int CurrentStreak, int RepliesThisMonth);

/// <param name="Title">A label for the line, ready to show.</param>
/// <param name="Note">The coach's reason for an award, or detail such as "Your 12th session".</param>
public sealed record PointsEntryResponse(Guid Id, int Points, PointsReason Reason, string Title, string? Note, DateTime CreatedAtUtc);

public sealed record AdminTodayReplyResponse(
    Guid Id, Guid AthleteUserId, string AthleteName, string Text, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, int CurrentStreak,
    int RepliesThisMonth);

/// <param name="Text">That day's Beyond Movement Today, as the athletes saw it.</param>
public sealed record TodayRepliesDayResponse(DateOnly Date, string Text, int ReplyCount, IReadOnlyList<AdminTodayReplyResponse> Replies);

public sealed record AthletePointsSummaryResponse(
    Guid AthleteUserId, string Name, int Balance, int CurrentStreak, int RepliesThisMonth, DateOnly? LastReplyOn);

/// <param name="Enabled">Whether this athlete has points yet (see <see cref="MyPointsResponse"/>).</param>
public sealed record AthletePointsResponse(int Balance, int CurrentStreak, int RepliesThisMonth, DateOnly? LastReplyOn, bool Enabled);

public sealed record AwardPointsRequest(IReadOnlyList<Guid>? AthleteUserIds, int Points, string? Reason);

public sealed record AwardPointsResponse(int Awarded, int Points, IReadOnlyList<Guid> AthleteUserIds);

public sealed record SaveShopItemRequest(string? Name, string? Description, int Points, string? ImageKey);

/// <param name="ImageUrl">A short-lived link to the picture, or null when the item has none.</param>
/// <param name="ImageKey">Send it back unchanged on an edit to keep the picture.</param>
public sealed record ShopItemResponse(
    Guid Id, string Name, string? Description, int Points, string? ImageKey, string? ImageUrl,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

public sealed record RequestShopImageUploadRequest(string? ContentType, long SizeBytes);

/// <param name="ImageKey">Put this in the item's imageKey once the PUT has succeeded.</param>
public sealed record ShopImageUploadResponse(
    string ImageKey, string UploadUrl, string Method, IReadOnlyDictionary<string, string> Headers,
    DateTime ExpiresAtUtc, long MaxSizeBytes);

// ---------------------------------------------------------------- validators

public sealed class SaveTodayReplyRequestValidator : AbstractValidator<SaveTodayReplyRequest>
{
    public SaveTodayReplyRequestValidator()
    {
        RuleFor(x => x.Text)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Write your response.")
            .MaximumLength(TodayReply.MaxTextLength);
    }
}

public sealed class AwardPointsRequestValidator : AbstractValidator<AwardPointsRequest>
{
    public const int MaxPoints = 100_000;

    public AwardPointsRequestValidator()
    {
        RuleFor(x => x.AthleteUserIds)
            .Must(x => x is { Count: > 0 }).WithMessage("Choose at least one athlete.")
            .Must(x => x is null || x.Count <= 200).WithMessage("Choose at most 200 athletes.");
        RuleFor(x => x.Points).InclusiveBetween(1, MaxPoints);
        RuleFor(x => x.Reason)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Write the reason.")
            .MaximumLength(PointsEntry.MaxNoteLength);
    }
}

public sealed class SaveShopItemRequestValidator : AbstractValidator<SaveShopItemRequest>
{
    public SaveShopItemRequestValidator()
    {
        RuleFor(x => x.Name)
            .Must(x => !string.IsNullOrWhiteSpace(x)).WithMessage("Name the item.")
            .MaximumLength(ShopItem.MaxNameLength);
        RuleFor(x => x.Description).MaximumLength(ShopItem.MaxDescriptionLength);
        RuleFor(x => x.Points).InclusiveBetween(1, ShopItem.MaxPoints);
    }
}

/// <summary>
/// Points: athletes earn them by replying to "Beyond Movement Today" and attending sessions, and
/// the coach awards them by hand. The coach reads replies and streaks and stocks the points shop
/// (athletes can't spend points yet).
/// </summary>
public static class PointsEndpoints
{
    private const string ProblemJson = "application/problem+json";

    private static readonly Error ShopItemNotFound =
        new(ApiErrorCodes.ShopItemNotFound, "No such item.", StatusCodes.Status404NotFound);

    private static readonly Error PointsNotAvailable =
        new(ApiErrorCodes.PointsNotAvailable, "Tokens are not available yet.", StatusCodes.Status403Forbidden);

    private static readonly Error AthleteNotFound =
        new(ApiErrorCodes.AthleteNotFound, "No such athlete.", StatusCodes.Status404NotFound);

    private static Error ShopImageInvalid(string message) =>
        new(ApiErrorCodes.ShopImageInvalid, message, StatusCodes.Status422UnprocessableEntity);

    public static IEndpointRouteBuilder MapPointsEndpoints(this IEndpointRouteBuilder app)
    {
        // ------------------------------------------------------------ everyone signed in
        app.MapGet("/api/v1/points/rules", (ClaimsPrincipal _) => Results.Ok(new PointsRulesResponse(PointsRules.Rules)))
            .ParentActsForAthlete()
            .WithTags("Points")
            .RequireAuthorization()
            .WithName("GetPointsRules")
            .WithSummary("What points are and how each one is earned.")
            .WithDescription(
                "The rules exactly as the server pays them, in display order. points is 0 for the " +
                "coach's awards, whose amount she decides.")
            .Produces<PointsRulesResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson);

        // ------------------------------------------------------------ athlete
        var me = app.MapGroup("/api/v1/me").WithTags("Points").RequireAuthorization("AthleteOnly");

        me.MapGet("/today", MyToday)
            .WithName("GetMyToday")
            .WithSummary("Today's Beyond Movement Today, with the athlete's own reply if any.")
            .WithDescription(
                "The same text as GET /me/quote. reply is null until the athlete replies. Replies " +
                "are for today only (the coach's calendar); yesterday's can no longer be changed.")
            .Produces<MyTodayResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        me.MapPut("/today/reply", SaveReply)
            .WithName("SaveMyTodayReply")
            .WithSummary("Reply to today's Beyond Movement Today, or edit today's reply.")
            .WithDescription(
                "Only the coach reads it. The first reply of the day earns 20 points " +
                "(pointsEarned: 20); editing it earns nothing more (pointsEarned: 0). text is " +
                "required, up to 1000 characters. 403 POINTS_NOT_AVAILABLE while points are being " +
                "tried by a few athletes and this athlete is not one of them.")
            .Produces<TodayReplySavedResponse>()
            .ProducesValidationProblem()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        // Parents read their child's points (X-Athlete-Id); they never reply for them.
        me.MapGet("/points", MyPoints)
            .ParentActsForAthlete()
            .WithName("GetMyPoints")
            .WithSummary("The athlete's points balance, reply streak, and whether they have points yet.")
            .WithDescription(
                "enabled is false while points are being tried by a few athletes first and this " +
                "athlete is not one of them: show no points tile, points page or reply button. " +
                "Once points launch it is true for everyone. currentStreak is the days in a row " +
                "replying to Beyond Movement Today; repliesThisMonth counts towards the monthly bonus.")
            .Produces<MyPointsResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        me.MapGet("/points/history", MyHistory)
            .ParentActsForAthlete()
            .WithName("GetMyPointsHistory")
            .WithSummary("Every line of the athlete's points, newest first, paged.")
            .WithDescription("Paged like GET /athletes (page from 1, pageSize default 20, at most 100).")
            .Produces<PagedResult<PointsEntryResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        // ------------------------------------------------------------ coach
        var coach = app.MapGroup("/api/v1").WithTags("Points").RequireAuthorization("AdminOnly");

        coach.MapGet("/today-replies", Replies)
            .WithName("ListTodayReplies")
            .WithSummary("Athletes' replies to Beyond Movement Today, one entry per day, newest first.")
            .WithDescription(
                "Paged by DAY (pageSize days, default 20). Today is always the first entry of page " +
                "1, even before anyone replies. Each day carries its text as the athletes saw it and " +
                "every reply, oldest first, with the athlete's current reply streak.")
            .Produces<PagedResult<TodayRepliesDayResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        coach.MapGet("/points/athletes", AthletesPoints)
            .WithName("ListAthletesPoints")
            .WithSummary("Every athlete's points balance and reply streak, by name.")
            .WithDescription(
                "Active and paused athletes, alphabetically. currentStreak counts days in a row up " +
                "to today, or up to yesterday when today has no reply yet; repliesThisMonth is the " +
                "count toward the monthly bonus (20 days).")
            .Produces<IReadOnlyList<AthletePointsSummaryResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        coach.MapGet("/athletes/{athleteId:guid}/points", AthletePoints)
            .WithName("GetAthletePoints")
            .WithSummary("One athlete's balance and reply streak.")
            .WithDescription("athleteId is the athlete's USER id. 404 ATHLETE_NOT_FOUND for another coach's athlete.")
            .Produces<AthletePointsResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        coach.MapGet("/athletes/{athleteId:guid}/points/history", AthleteHistory)
            .WithName("GetAthletePointsHistory")
            .WithSummary("One athlete's points history, newest first, paged.")
            .Produces<PagedResult<PointsEntryResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        coach.MapPost("/points/awards", Award)
            .WithName("AwardPoints")
            .WithSummary("Give the same number of points to one or more athletes, with a reason.")
            .WithDescription(
                "points 1 to 100000; reason required (up to 300), shown to the athlete in their " +
                "history and in a notification. Every id must be one of the coach's athletes, or " +
                "nothing is awarded: 404 ATHLETE_NOT_FOUND. Points are never taken away.")
            .Produces<AwardPointsResponse>()
            .ProducesValidationProblem()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        coach.MapGet("/shop-items", ListShop)
            .WithName("ListShopItems")
            .WithSummary("The coach's points shop items, cheapest first.")
            .Produces<IReadOnlyList<ShopItemResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson);

        coach.MapPost("/shop-items/image-uploads", RequestImageUpload)
            .WithName("RequestShopImageUpload")
            .WithSummary("A pre-signed PUT for a shop item's picture.")
            .WithDescription(
                "contentType image/jpeg, image/png or image/webp; sizeBytes the exact size. PUT the " +
                "bytes to uploadUrl with the given headers, then save the item with imageKey. The " +
                "picture is checked (size, type and file signature) when the item is saved.")
            .Produces<ShopImageUploadResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        coach.MapPost("/shop-items", CreateShopItem)
            .WithName("CreateShopItem")
            .WithSummary("Add an item to the points shop.")
            .WithDescription(
                "name required (up to 100), description optional (up to 500), points 1 to 1000000, " +
                "imageKey optional (from POST /shop-items/image-uploads). 422 SHOP_IMAGE_INVALID " +
                "when the picture was not uploaded or is not the declared image.")
            .Produces<ShopItemResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        coach.MapPut("/shop-items/{id:guid}", EditShopItem)
            .WithName("EditShopItem")
            .WithSummary("Replace a shop item. Send imageKey unchanged to keep the picture, null to remove it.")
            .Produces<ShopItemResponse>()
            .ProducesValidationProblem()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        coach.MapDelete("/shop-items/{id:guid}", DeleteShopItem)
            .WithName("DeleteShopItem")
            .WithSummary("Remove a shop item and its picture.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        return app;
    }

    // ---------------------------------------------------------------- athlete handlers

    private static async Task<IResult> MyToday(
        DailyQuotes daily, AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();

        var today = await daily.TodayAsync(coachId, ct);
        var reply = await db.TodayReplies.AsNoTracking()
            .SingleOrDefaultAsync(x => x.AthleteUserId == userId && x.Date == today.Date, ct);

        return Results.Ok(new MyTodayResponse(today.Date, today.Text, today.Author,
            reply is null ? null : ToResponse(reply), PointsRules.TodayReply));
    }

    private static async Task<IResult> SaveReply(
        SaveTodayReplyRequest request, IValidator<SaveTodayReplyRequest> validator,
        DailyQuotes daily, PointsService points, PointsAccess access, PointsNotifications notifications,
        AppDbContext db, IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();
        if (!await access.IsOnAsync(userId, ct)) return PointsNotAvailable.ToProblem(http);

        var today = await daily.TodayAsync(coachId, ct);
        var reply = await db.TodayReplies.SingleOrDefaultAsync(x => x.AthleteUserId == userId && x.Date == today.Date, ct);
        var earned = 0;
        PointsEntry? earnedLine = null;
        var shared = false;

        if (reply is null)
        {
            reply = TodayReply.Write(coachId, userId, today.Date, today.Text, request.Text!, clock.UtcNow);
            db.TodayReplies.Add(reply);
            earnedLine = await points.AddAsync(coachId, userId, PointsRules.TodayReply, PointsReason.TodayReply,
                $"today:{today.Date:yyyy-MM-dd}", ct);
            if (earnedLine is not null) earned = PointsRules.TodayReply;

            try
            {
                await db.SaveChangesAsync(ct);
                shared = true;
            }
            catch (DbUpdateException)
            {
                // Two first replies at the same moment (a double tap): the other one won and was
                // paid. Save this text over it as an edit.
                db.ChangeTracker.Clear();
                reply = await db.TodayReplies.SingleAsync(x => x.AthleteUserId == userId && x.Date == today.Date, ct);
                reply.Edit(request.Text!, clock.UtcNow);
                await db.SaveChangesAsync(ct);
                earned = 0;
                earnedLine = null;
            }
        }
        else
        {
            reply.Edit(request.Text!, clock.UtcNow);
            await db.SaveChangesAsync(ct);
        }

        // Told like any other points (and the parent gets a copy).
        if (earnedLine is not null) await notifications.EarnedAsync([earnedLine], ct);

        // The coach hears about the first response of the day only (unless she turned it off), not edits.
        if (shared) await notifications.ReplySharedAsync(coachId, userId, reply.Id, ct);

        return Results.Ok(new TodayReplySavedResponse(ToResponse(reply), earned, await points.BalanceAsync(userId, ct)));
    }

    private static async Task<IResult> MyPoints(
        PointsService points, PointsAccess access, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();
        var streak = (await points.StreaksAsync(coachId, [userId], ct))[userId];
        return Results.Ok(new MyPointsResponse(await points.BalanceAsync(userId, ct), await access.IsOnAsync(userId, ct),
            streak.CurrentStreak, streak.RepliesThisMonth));
    }

    private static async Task<IResult> MyHistory(
        int? page, int? pageSize, AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        return Results.Ok(await HistoryAsync(db, userId, page, pageSize, ct));
    }

    // ---------------------------------------------------------------- coach handlers

    private static async Task<IResult> Replies(
        int? page, int? pageSize, DailyQuotes daily, PointsService points, AppDbContext db,
        ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        var (p, size) = PagedResult<TodayRepliesDayResponse>.Normalize(page, pageSize);

        var today = await daily.TodayAsync(coachId, ct);
        var replyDays = await db.TodayReplies.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.Date != today.Date)
            .Select(x => x.Date).Distinct()
            .OrderByDescending(x => x)
            .ToListAsync(ct);

        var days = new List<DateOnly> { today.Date };
        days.AddRange(replyDays);
        var pageDays = days.Skip((p - 1) * size).Take(size).ToList();

        var rows = await (
            from reply in db.TodayReplies.AsNoTracking()
            join user in db.Users.AsNoTracking() on reply.AthleteUserId equals user.Id
            where reply.CoachId == coachId && pageDays.Contains(reply.Date)
            orderby reply.CreatedAtUtc
            select new { reply, Name = user.FullName ?? user.Email })
            .ToListAsync(ct);

        var streaks = await points.StreaksAsync(coachId, rows.Select(x => x.reply.AthleteUserId).ToList(), ct);

        var items = pageDays.Select(day =>
        {
            var replies = rows.Where(x => x.reply.Date == day).ToList();
            var text = day == today.Date ? today.Text : replies.FirstOrDefault()?.reply.TodayText ?? string.Empty;
            return new TodayRepliesDayResponse(day, text, replies.Count, replies
                .Select(x => new AdminTodayReplyResponse(
                    x.reply.Id, x.reply.AthleteUserId, x.Name, x.reply.Text, x.reply.CreatedAtUtc,
                    x.reply.UpdatedAtUtc, streaks[x.reply.AthleteUserId].CurrentStreak,
                    streaks[x.reply.AthleteUserId].RepliesThisMonth))
                .ToList());
        }).ToList();

        return Results.Ok(new PagedResult<TodayRepliesDayResponse>(items, p, size, days.Count));
    }

    private static async Task<IResult> AthletesPoints(
        PointsService points, PointsAccess access, AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        // While points are being tried, only the trial athletes are listed, so nobody is given
        // points they cannot see yet.
        var athletes = await access.OnlyOn(db.Users.AsNoTracking())
            .Where(x => x.CoachId == coachId && x.Role == UserRole.Athlete
                        && (x.Status == UserStatus.Active || x.Status == UserStatus.Paused))
            .Select(x => new { x.Id, Name = x.FullName ?? x.Email })
            .ToListAsync(ct);
        var ids = athletes.Select(x => x.Id).ToList();

        var balances = await db.PointsEntries.AsNoTracking()
            .Where(x => ids.Contains(x.AthleteUserId))
            .GroupBy(x => x.AthleteUserId)
            .Select(g => new { g.Key, Total = g.Sum(x => x.Points) })
            .ToDictionaryAsync(x => x.Key, x => x.Total, ct);
        var streaks = await points.StreaksAsync(coachId, ids, ct);

        return Results.Ok(athletes
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x =>
            {
                var s = streaks[x.Id];
                return new AthletePointsSummaryResponse(x.Id, x.Name, balances.GetValueOrDefault(x.Id),
                    s.CurrentStreak, s.RepliesThisMonth, s.LastReplyOn);
            })
            .ToList());
    }

    private static async Task<IResult> AthletePoints(
        Guid athleteId, PointsService points, PointsAccess access, AppDbContext db, ClaimsPrincipal principal,
        HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        if (!await IsCoachsAthleteAsync(db, coachId, athleteId, ct)) return AthleteNotFound.ToProblem(http);

        var streak = (await points.StreaksAsync(coachId, [athleteId], ct))[athleteId];
        return Results.Ok(new AthletePointsResponse(
            await points.BalanceAsync(athleteId, ct), streak.CurrentStreak, streak.RepliesThisMonth, streak.LastReplyOn,
            await access.IsOnAsync(athleteId, ct)));
    }

    private static async Task<IResult> AthleteHistory(
        Guid athleteId, int? page, int? pageSize, AppDbContext db, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();
        if (!await IsCoachsAthleteAsync(db, coachId, athleteId, ct)) return AthleteNotFound.ToProblem(http);
        return Results.Ok(await HistoryAsync(db, athleteId, page, pageSize, ct));
    }

    private static async Task<IResult> Award(
        AwardPointsRequest request, IValidator<AwardPointsRequest> validator, PointsService points,
        PointsAccess access, PointsNotifications notifications, AppDbContext db, IAuditLogger audit,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);

        if (!principal.TryGetIdentity(out var actorId, out var coachId)) return Results.Unauthorized();

        var ids = request.AthleteUserIds!.Distinct().ToList();
        // An athlete who doesn't have points yet (while they are being tried) is treated as unknown.
        var known = await access.OnlyOn(db.Users.AsNoTracking())
            .CountAsync(x => ids.Contains(x.Id) && x.CoachId == coachId && x.Role == UserRole.Athlete, ct);
        if (known != ids.Count) return AthleteNotFound.ToProblem(http);

        var award = Guid.NewGuid();
        var entries = new List<PointsEntry>();
        foreach (var id in ids)
        {
            if (await points.AddAsync(coachId, id, request.Points, PointsReason.CoachAward, $"award:{award}", ct,
                    note: request.Reason, awardedBy: actorId) is { } entry)
                entries.Add(entry);
        }

        await db.SaveChangesAsync(ct);
        await audit.WriteAsync("PointsAwarded", actorId,
            $"award={award} points={request.Points} athletes={string.Join(',', ids)}", ct);
        await notifications.EarnedAsync(entries, ct);

        return Results.Ok(new AwardPointsResponse(entries.Count, request.Points, ids));
    }

    private static async Task<IResult> ListShop(
        AppDbContext db, IObjectStorage storage, IOptions<StorageOptions> options, ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var items = await db.ShopItems.AsNoTracking()
            .Where(x => x.CoachId == coachId)
            .OrderBy(x => x.Points).ThenBy(x => x.Name)
            .ToListAsync(ct);

        var result = new List<ShopItemResponse>(items.Count);
        foreach (var item in items) result.Add(await ToResponseAsync(item, storage, options.Value));
        return Results.Ok(result);
    }

    private static async Task<IResult> RequestImageUpload(
        RequestShopImageUploadRequest request, IObjectStorage storage, IOptions<StorageOptions> options,
        HttpContext http)
    {
        var contentType = request.ContentType?.Trim().ToLowerInvariant();
        if (!SessionNoteAttachment.IsSupportedContentType(contentType))
            return ShopImageInvalid("The picture must be a JPEG, PNG or WebP image.").ToProblem(http);

        var max = options.Value.MaxImageBytes;
        if (request.SizeBytes <= 0 || request.SizeBytes > max)
            return ShopImageInvalid($"The picture must be at most {max / (1024 * 1024)} MB.").ToProblem(http);

        var key = $"{ShopItem.ImageKeyPrefix}{Guid.NewGuid():N}.{SessionNoteAttachment.ExtensionFor(contentType!)}";
        var upload = await storage.PresignUploadAsync(key, contentType!, options.Value.UploadUrlLifetime);

        return Results.Ok(new ShopImageUploadResponse(
            key, upload.Url, "PUT", new Dictionary<string, string> { ["Content-Type"] = contentType! },
            upload.ExpiresAtUtc, max));
    }

    private static async Task<IResult> CreateShopItem(
        SaveShopItemRequest request, IValidator<SaveShopItemRequest> validator, AppDbContext db,
        IObjectStorage storage, IOptions<StorageOptions> options, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var imageKey = string.IsNullOrWhiteSpace(request.ImageKey) ? null : request.ImageKey.Trim();
        if (imageKey is not null && await CheckImageAsync(imageKey, storage, options.Value, ct) is { } problem)
            return ShopImageInvalid(problem).ToProblem(http);

        var item = ShopItem.Create(coachId, request.Name!, request.Description, request.Points, imageKey, clock.UtcNow);
        db.ShopItems.Add(item);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/v1/shop-items/{item.Id}", await ToResponseAsync(item, storage, options.Value));
    }

    private static async Task<IResult> EditShopItem(
        Guid id, SaveShopItemRequest request, IValidator<SaveShopItemRequest> validator, AppDbContext db,
        IObjectStorage storage, IOptions<StorageOptions> options, IClock clock, ILoggerFactory loggers,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var item = await db.ShopItems.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (item is null) return ShopItemNotFound.ToProblem(http);

        var imageKey = string.IsNullOrWhiteSpace(request.ImageKey) ? null : request.ImageKey.Trim();
        var previous = item.ImageKey;
        if (imageKey is not null && imageKey != previous
            && await CheckImageAsync(imageKey, storage, options.Value, ct) is { } problem)
            return ShopImageInvalid(problem).ToProblem(http);

        item.Update(request.Name!, request.Description, request.Points, imageKey, clock.UtcNow);
        await db.SaveChangesAsync(ct);

        if (previous is not null && previous != imageKey) await RemoveImageAsync(storage, previous, loggers, ct);

        return Results.Ok(await ToResponseAsync(item, storage, options.Value));
    }

    private static async Task<IResult> DeleteShopItem(
        Guid id, AppDbContext db, IObjectStorage storage, ILoggerFactory loggers,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var item = await db.ShopItems.SingleOrDefaultAsync(x => x.Id == id && x.CoachId == coachId, ct);
        if (item is null) return ShopItemNotFound.ToProblem(http);

        db.ShopItems.Remove(item);
        await db.SaveChangesAsync(ct);
        if (item.ImageKey is { } key) await RemoveImageAsync(storage, key, loggers, ct);

        return Results.NoContent();
    }

    // ---------------------------------------------------------------- helpers

    private static TodayReplyResponse ToResponse(TodayReply x) => new(x.Id, x.Text, x.CreatedAtUtc, x.UpdatedAtUtc);

    private static string TitleFor(PointsReason reason) => reason switch
    {
        PointsReason.TodayReply => "Beyond Movement Today",
        PointsReason.SessionAttended => "From Mind To Body - Weekly Dose",
        PointsReason.PackagesBonus => "From Mind To Body - Consistently!",
        PointsReason.MonthlyReplies => "Beyond Movement Today Guru",
        PointsReason.CoachAward => "Above & Beyond",
        _ => "Points"
    };

    private static async Task<PagedResult<PointsEntryResponse>> HistoryAsync(
        AppDbContext db, Guid athleteUserId, int? page, int? pageSize, CancellationToken ct)
    {
        var (p, size) = PagedResult<PointsEntryResponse>.Normalize(page, pageSize);
        var query = db.PointsEntries.AsNoTracking().Where(x => x.AthleteUserId == athleteUserId);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Points).ThenBy(x => x.Id)
            .Skip((p - 1) * size).Take(size)
            .ToListAsync(ct);

        return new PagedResult<PointsEntryResponse>(rows
            .Select(x => new PointsEntryResponse(x.Id, x.Points, x.Reason, TitleFor(x.Reason), x.Note, x.CreatedAtUtc))
            .ToList(), p, size, total);
    }

    private static Task<bool> IsCoachsAthleteAsync(AppDbContext db, Guid coachId, Guid athleteUserId, CancellationToken ct) =>
        db.Users.AsNoTracking().AnyAsync(x => x.Id == athleteUserId && x.CoachId == coachId && x.Role == UserRole.Athlete, ct);

    /// <returns>Why the picture can't be used, or null when it is fine.</returns>
    private static async Task<string?> CheckImageAsync(
        string key, IObjectStorage storage, StorageOptions options, CancellationToken ct)
    {
        // Only keys this API hands out: shop-items/{32 hex}.{jpg|png|webp}.
        var name = key.StartsWith(ShopItem.ImageKeyPrefix, StringComparison.Ordinal) ? key[ShopItem.ImageKeyPrefix.Length..] : null;
        var parts = name?.Split('.');
        if (parts is not [var stem, var ext] || stem.Length != 32 || !Guid.TryParseExact(stem, "N", out _)
            || ext is not ("jpg" or "png" or "webp"))
            return "That picture was not uploaded here.";

        var info = await storage.GetInfoAsync(key, ct);
        if (info is null) return "The picture has not been uploaded yet.";
        if (info.SizeBytes <= 0 || info.SizeBytes > options.MaxImageBytes) return "The picture is empty or too large.";

        var contentType = ext switch { "jpg" => SessionNoteAttachment.JpegContentType, "png" => SessionNoteAttachment.PngContentType, _ => SessionNoteAttachment.WebpContentType };
        var header = await storage.ReadPrefixAsync(key, SessionNoteAttachment.SignatureLength, ct);
        return SessionNoteAttachment.SignatureMatches(contentType, header) ? null : "The file is not a valid image.";
    }

    private static async Task RemoveImageAsync(IObjectStorage storage, string key, ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            await storage.DeleteAsync(key, ct);
        }
        catch (StorageUnavailableException ex)
        {
            loggers.CreateLogger(nameof(PointsEndpoints)).LogWarning(ex, "Could not delete shop picture {Key}", key);
        }
    }

    private static async Task<ShopItemResponse> ToResponseAsync(ShopItem x, IObjectStorage storage, StorageOptions options)
    {
        string? url = null;
        if (x.ImageKey is { } key)
        {
            try
            {
                url = (await storage.PresignDownloadAsync(key, options.DownloadUrlLifetime)).Url;
            }
            catch (StorageUnavailableException)
            {
                // The list still loads without its pictures.
            }
        }

        return new ShopItemResponse(x.Id, x.Name, x.Description, x.Points, x.ImageKey, url, x.CreatedAtUtc, x.UpdatedAtUtc);
    }
}
