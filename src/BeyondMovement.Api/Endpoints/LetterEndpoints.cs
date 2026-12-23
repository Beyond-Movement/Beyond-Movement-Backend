using System.Security.Claims;
using BeyondMovement.Api.Letters;
using BeyondMovement.Api.Storage;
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

/// <summary>Where an athlete's letter stands, from their side.</summary>
public enum LetterState
{
    /// <summary>Nothing written yet, and there is still time.</summary>
    NotStarted,

    /// <summary>Being written. The text and photos come back so the athlete can carry on.</summary>
    Draft,

    /// <summary>Sealed and counting down. Its content is not sent to the athlete.</summary>
    Sealed,

    /// <summary>Opened: the athlete can read it again.</summary>
    Open,

    /// <summary>The time to write has passed and no letter was sealed. The app shows nothing.</summary>
    Closed
}

public sealed record LetterPhotoResponse(string Key, string? Url);

/// <summary>
/// The athlete's letter. <c>enabled</c> false means the feature is not on for them: show nothing.
/// <c>body</c> and <c>photos</c> are only sent while it is a draft or once it is open.
/// <c>filledMonths</c> (0–12) drives the logo, the month name and the dots; <c>monthsLeft</c> is
/// 12 minus it (0 in December, when it is full but still locked until the 31st).
/// </summary>
public sealed record MyLetterResponse(
    bool Enabled,
    int Year,
    LetterState State,
    bool CanWrite,
    DateTime WriteDeadlineUtc,
    string? Body,
    IReadOnlyList<LetterPhotoResponse> Photos,
    DateTime? SealedAtUtc,
    DateTime? OpensAtUtc,
    int FilledMonths,
    int MonthsLeft,
    bool FirstOpen,
    bool Demo,
    DateTime? UpdatedAtUtc);

public sealed record SaveLetterRequest(string? Body, IReadOnlyList<string>? PhotoKeys);

public sealed record RequestLetterPhotoUploadRequest(string? ContentType, long SizeBytes);

public sealed record LetterPhotoUploadResponse(
    string Key, string UploadUrl, string Method, IReadOnlyDictionary<string, string> Headers,
    DateTime ExpiresAtUtc, long MaxSizeBytes);

/// <summary>An athlete's letter as the coach reads it: always in full, sealed or not.</summary>
public sealed record CoachLetterResponse(
    Guid AthleteUserId,
    int Year,
    LetterState State,
    string Body,
    IReadOnlyList<LetterPhotoResponse> Photos,
    DateTime? SealedAtUtc,
    DateTime? OpensAtUtc,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

/// <summary>One letter in the coach's list. The text is not included: open it by athlete.</summary>
public sealed record CoachLetterListItem(
    Guid AthleteUserId,
    string? AthleteName,
    LetterState State,
    int PhotoCount,
    DateTime? SealedAtUtc,
    DateTime? OpensAtUtc,
    DateTime UpdatedAtUtc);

/// <summary>Every letter started for <c>year</c>, sealed ones first, then by athlete name.</summary>
public sealed record CoachLettersResponse(int Year, IReadOnlyList<CoachLetterListItem> Letters);

public sealed class SaveLetterRequestValidator : AbstractValidator<SaveLetterRequest>
{
    public SaveLetterRequestValidator()
    {
        RuleFor(x => x.Body).MaximumLength(Letter.MaxBodyLength);
        RuleFor(x => x.PhotoKeys)
            .Must(x => x is null || x.Count <= Letter.MaxPhotos)
            .WithMessage($"A letter can have at most {Letter.MaxPhotos} photos.");
        RuleForEach(x => x.PhotoKeys).NotEmpty().MaximumLength(Letter.MaxPhotoKeyLength);
    }
}

/// <summary>
/// "Letter to my {year} self". The athlete writes it (saved as they go), seals it, and reads it
/// again when it opens at the end of the year. The coach can read any athlete's letter at any
/// time. Parents never reach these endpoints: none of them opts in to parent access.
/// </summary>
public static class LetterEndpoints
{
    public const string PhotoKeyPrefix = "letters/";

    private static readonly Error NotAvailable =
        new(ApiErrorCodes.LetterNotAvailable, "Letters are not available yet.", StatusCodes.Status404NotFound);
    private static readonly Error NotFound =
        new(ApiErrorCodes.LetterNotFound, "There is no letter.", StatusCodes.Status404NotFound);
    private static readonly Error Sealed =
        new(ApiErrorCodes.LetterSealed, "Your letter is sealed, so it can't be changed.", StatusCodes.Status409Conflict);
    private static readonly Error WindowClosed =
        new(ApiErrorCodes.LetterWindowClosed, "The time to write this letter has passed.", StatusCodes.Status409Conflict);
    private static readonly Error Empty =
        new(ApiErrorCodes.LetterEmpty, "Write something or add a photo before sealing your letter.", StatusCodes.Status422UnprocessableEntity);
    private static readonly Error AthleteNotFound =
        new(ApiErrorCodes.AthleteNotFound, "No such athlete.", StatusCodes.Status404NotFound);

    private static Error PhotoInvalid(string message) =>
        new(ApiErrorCodes.LetterPhotoInvalid, message, StatusCodes.Status422UnprocessableEntity);

    private const string ProblemJson = "application/problem+json";

    public static IEndpointRouteBuilder MapLetterEndpoints(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/api/v1/me/letter").WithTags("Letters").RequireAuthorization("AthleteOnly");

        me.MapGet(string.Empty, Mine)
            .WithName("GetMyLetter")
            .WithSummary("The athlete's letter to their future self, and where its countdown stands.")
            .WithDescription(
                "Always 200. enabled false means the feature is not on for this athlete, and the " +
                "app shows no entry point. state is NotStarted, Draft, Sealed, Open or Closed " +
                "(the writing window passed with nothing sealed). body and photos are only sent for " +
                "a Draft or once Open: while Sealed the athlete cannot read it. filledMonths (0-12) " +
                "is the one number the logo, month name and dots come from, worked out on the " +
                "server in Cairo time; monthsLeft is 12 minus it. firstOpen is true the first time " +
                "an Open letter is fetched before POST /me/letter/opened. demo is true while the " +
                "demo clock is on, when a letter opens minutes or hours after sealing rather than on 31 Dec.")
            .Produces<MyLetterResponse>();

        me.MapPut(string.Empty, Save)
            .WithName("SaveMyLetter")
            .WithSummary("Save the letter as it is being written.")
            .WithDescription(
                "Creates the draft on first save and replaces its text and photos after that, so " +
                "the app can save as the athlete types. photoKeys are keys from " +
                "POST /me/letter/photo-uploads, already uploaded, at most 5. 409 LETTER_SEALED " +
                "once sealed, 409 LETTER_WINDOW_CLOSED after the writing deadline, 422 " +
                "LETTER_PHOTO_INVALID for a photo that was not uploaded here or is not an image.")
            .Produces<MyLetterResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        me.MapPost("/photo-uploads", RequestPhotoUpload)
            .WithName("RequestLetterPhotoUpload")
            .WithSummary("Get a URL to upload a photo of a handwritten letter.")
            .WithDescription(
                "PUT the image to uploadUrl with the given headers, then include key in photoKeys " +
                "on PUT /me/letter. JPEG, PNG or WebP, up to maxSizeBytes.")
            .Produces<LetterPhotoUploadResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        me.MapPost("/seal", Seal)
            .WithName("SealMyLetter")
            .WithSummary("Seal the letter until it opens.")
            .WithDescription(
                "Seals what was last saved. Call it when the athlete taps Seal, before the " +
                "animation, so a dropped connection cannot lose it. Sealing a sealed letter " +
                "answers 200 with it unchanged. 422 LETTER_EMPTY with no text and no photo, 404 " +
                "LETTER_NOT_FOUND before anything was saved, 409 LETTER_WINDOW_CLOSED after the " +
                "deadline. The response no longer carries the body.")
            .Produces<MyLetterResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        me.MapPost("/opened", Opened)
            .WithName("MarkMyLetterOpened")
            .WithSummary("Record that the athlete has seen their letter open.")
            .WithDescription(
                "After this, firstOpen is false, so the celebration plays once. Does nothing " +
                "for a letter that has not opened.")
            .Produces<MyLetterResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        me.MapDelete(string.Empty, StartOver)
            .WithName("StartMyLetterOver")
            .WithSummary("Demo only: throw the letter away to try the journey again.")
            .WithDescription(
                "Only while the demo clock is on (demo true); otherwise 404. A real letter can " +
                "never be deleted.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        var coach = app.MapGroup("/api/v1/athletes").WithTags("Letters").RequireAuthorization("AdminOnly");

        coach.MapGet("/{athleteId:guid}/letter", ForCoach)
            .WithName("GetAthleteLetter")
            .WithSummary("Read an athlete's letter, sealed or not.")
            .WithDescription(
                "The coach can read every letter in full at any time. athleteId is the athlete's " +
                "user id. 404 LETTER_NOT_FOUND when they have not started one for this year.")
            .Produces<CoachLetterResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        app.MapGet("/api/v1/letters", ListForCoach)
            .WithTags("Letters")
            .RequireAuthorization("AdminOnly")
            .WithName("ListLetters")
            .WithSummary("Every athlete's letter for this year, for the coach.")
            .WithDescription(
                "One row per letter that has been started (drafts included), without the text. " +
                "Open one with GET /athletes/{athleteUserId}/letter. Sealed and open letters come " +
                "first, then drafts, each by athlete name.")
            .Produces<CoachLettersResponse>();

        return app;
    }

    // ---------------------------------------------------------------- athlete

    private static async Task<IResult> Mine(
        LetterSettings settings, AppDbContext db, IObjectStorage storage, IOptions<StorageOptions> options,
        IClock clock, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        var letter = await FindAsync(db, userId, settings.Year, track: false, ct);
        return Results.Ok(await MineAsync(letter, settings, await settings.IsOnAsync(userId, ct),
            storage, options.Value, clock.UtcNow));
    }

    private static async Task<IResult> Save(
        SaveLetterRequest request, IValidator<SaveLetterRequest> validator, LetterSettings settings,
        AppDbContext db, IObjectStorage storage, IOptions<StorageOptions> options, IClock clock,
        ILoggerFactory loggers, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return validation.ToValidationProblem(http);
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return Results.Unauthorized();
        if (!await settings.IsOnAsync(userId, ct)) return NotAvailable.ToProblem(http);

        var now = clock.UtcNow;
        var letter = await FindAsync(db, userId, settings.Year, track: true, ct);
        if (letter?.IsSealed == true) return Sealed.ToProblem(http);
        if (now >= LetterCalendar.WriteDeadlineUtc(settings.Year)) return WindowClosed.ToProblem(http);

        var keys = (request.PhotoKeys ?? []).Select(x => x.Trim()).Distinct().ToList();
        var previous = letter?.PhotoKeys ?? [];
        foreach (var key in keys.Except(previous))
        {
            if (await UploadedImages.CheckAsync(PhotoKeyPrefix, key, storage, options.Value, ct) is { } problem)
                return PhotoInvalid(problem).ToProblem(http);
        }

        if (letter is null)
        {
            letter = Letter.Start(coachId, userId, settings.Year, now);
            db.Letters.Add(letter);
        }

        var removed = previous.Except(keys).ToList();
        letter.SaveDraft(request.Body ?? "", keys, now);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two first saves at once (the app saves as the athlete types): the other one made the
            // letter, so write this text over it.
            db.ChangeTracker.Clear();
            letter = await FindAsync(db, userId, settings.Year, track: true, ct);
            if (letter is null) throw;
            if (letter.IsSealed) return Sealed.ToProblem(http);
            letter.SaveDraft(request.Body ?? "", keys, now);
            await db.SaveChangesAsync(ct);
        }

        foreach (var key in removed) await RemovePhotoAsync(storage, key, loggers, ct);

        return Results.Ok(await MineAsync(letter, settings, true, storage, options.Value, now));
    }

    private static async Task<IResult> RequestPhotoUpload(
        RequestLetterPhotoUploadRequest request, LetterSettings settings, AppDbContext db,
        IObjectStorage storage, IOptions<StorageOptions> options, IClock clock,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        if (!await settings.IsOnAsync(userId, ct)) return NotAvailable.ToProblem(http);
        if (clock.UtcNow >= LetterCalendar.WriteDeadlineUtc(settings.Year)) return WindowClosed.ToProblem(http);
        if (await db.Letters.AsNoTracking().AnyAsync(x => x.AthleteUserId == userId && x.Year == settings.Year
                && x.Status == LetterStatus.Sealed, ct))
            return Sealed.ToProblem(http);

        var contentType = request.ContentType?.Trim().ToLowerInvariant();
        if (!SessionNoteAttachment.IsSupportedContentType(contentType))
            return PhotoInvalid("The photo must be a JPEG, PNG or WebP image.").ToProblem(http);

        var max = options.Value.MaxImageBytes;
        if (request.SizeBytes <= 0 || request.SizeBytes > max)
            return PhotoInvalid($"The photo must be at most {max / (1024 * 1024)} MB.").ToProblem(http);

        var key = UploadedImages.NewKey(PhotoKeyPrefix, contentType!);
        var upload = await storage.PresignUploadAsync(key, contentType!, options.Value.UploadUrlLifetime);

        return Results.Ok(new LetterPhotoUploadResponse(
            key, upload.Url, "PUT", new Dictionary<string, string> { ["Content-Type"] = contentType! },
            upload.ExpiresAtUtc, max));
    }

    private static async Task<IResult> Seal(
        LetterSettings settings, AppDbContext db, IObjectStorage storage, IOptions<StorageOptions> options,
        IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        if (!await settings.IsOnAsync(userId, ct)) return NotAvailable.ToProblem(http);

        var now = clock.UtcNow;
        var letter = await FindAsync(db, userId, settings.Year, track: true, ct);
        if (letter is null) return NotFound.ToProblem(http);

        if (!letter.IsSealed)
        {
            if (now >= LetterCalendar.WriteDeadlineUtc(settings.Year)) return WindowClosed.ToProblem(http);
            if (letter.IsEmpty) return Empty.ToProblem(http);

            var demo = settings.DemoSpan;
            var opensAt = demo is { } span ? now + span : LetterCalendar.OpensAtUtc(settings.Year);
            letter.Seal(opensAt, demo is not null, now);

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // A double tap: the other request sealed it. Answer with the letter as it now is.
                db.ChangeTracker.Clear();
                letter = (await FindAsync(db, userId, settings.Year, track: false, ct))!;
            }
        }

        return Results.Ok(await MineAsync(letter, settings, true, storage, options.Value, now));
    }

    private static async Task<IResult> Opened(
        LetterSettings settings, AppDbContext db, IObjectStorage storage, IOptions<StorageOptions> options,
        IClock clock, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        if (!await settings.IsOnAsync(userId, ct)) return NotAvailable.ToProblem(http);

        var now = clock.UtcNow;
        var letter = await FindAsync(db, userId, settings.Year, track: true, ct);
        if (letter is null) return NotFound.ToProblem(http);

        if (letter.IsOpen(now) && letter.FirstOpenedAtUtc is null)
        {
            letter.MarkOpened(now);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Recorded by another request a moment ago, which is all this wanted.
                db.ChangeTracker.Clear();
                letter = (await FindAsync(db, userId, settings.Year, track: false, ct))!;
            }
        }

        return Results.Ok(await MineAsync(letter, settings, true, storage, options.Value, now));
    }

    private static async Task<IResult> StartOver(
        LetterSettings settings, AppDbContext db, IObjectStorage storage, ILoggerFactory loggers,
        ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out var userId, out _)) return Results.Unauthorized();
        if (settings.DemoSpan is null || !await settings.IsOnAsync(userId, ct)) return NotAvailable.ToProblem(http);

        var letter = await FindAsync(db, userId, settings.Year, track: true, ct);
        if (letter is null) return NotFound.ToProblem(http);

        // Only a letter written on the demo clock, or a draft: a real sealed letter is never thrown away.
        if (letter.IsSealed && !letter.DemoClock) return Sealed.ToProblem(http);

        var keys = letter.PhotoKeys.ToList();
        db.Letters.Remove(letter);
        await db.SaveChangesAsync(ct);
        foreach (var key in keys) await RemovePhotoAsync(storage, key, loggers, ct);

        return Results.NoContent();
    }

    // ---------------------------------------------------------------- coach

    private static async Task<IResult> ForCoach(
        Guid athleteId, LetterSettings settings, AppDbContext db, IObjectStorage storage,
        IOptions<StorageOptions> options, IClock clock, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var isAthlete = await db.Users.AsNoTracking()
            .AnyAsync(x => x.Id == athleteId && x.CoachId == coachId && x.Role == UserRole.Athlete, ct);
        if (!isAthlete) return AthleteNotFound.ToProblem(http);

        var letter = await db.Letters.AsNoTracking()
            .SingleOrDefaultAsync(x => x.AthleteUserId == athleteId && x.CoachId == coachId && x.Year == settings.Year, ct);
        if (letter is null) return NotFound.ToProblem(http);

        var now = clock.UtcNow;
        return Results.Ok(new CoachLetterResponse(
            letter.AthleteUserId, letter.Year, StateOf(letter, settings.Year, now), letter.Body,
            await PhotosAsync(letter.PhotoKeys, storage, options.Value), letter.SealedAtUtc, letter.OpensAtUtc,
            letter.CreatedAtUtc, letter.UpdatedAtUtc));
    }

    private static async Task<IResult> ListForCoach(
        LetterSettings settings, AppDbContext db, IClock clock, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetIdentity(out _, out var coachId)) return Results.Unauthorized();

        var year = settings.Year;
        var rows = await db.Letters.AsNoTracking()
            .Where(x => x.CoachId == coachId && x.Year == year)
            .Join(db.Users.AsNoTracking(), l => l.AthleteUserId, u => u.Id, (l, u) => new { Letter = l, u.FullName })
            .ToListAsync(ct);

        var now = clock.UtcNow;
        var letters = rows
            .Select(x => new CoachLetterListItem(
                x.Letter.AthleteUserId, x.FullName, StateOf(x.Letter, year, now), x.Letter.PhotoKeys.Count,
                x.Letter.SealedAtUtc, x.Letter.OpensAtUtc, x.Letter.UpdatedAtUtc))
            .OrderBy(x => x.SealedAtUtc is null)
            .ThenBy(x => x.AthleteName ?? "\uffff", StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Results.Ok(new CoachLettersResponse(year, letters));
    }

    // ---------------------------------------------------------------- shared

    private static Task<Letter?> FindAsync(AppDbContext db, Guid userId, int year, bool track, CancellationToken ct)
    {
        var letters = track ? db.Letters : db.Letters.AsNoTracking();
        return letters.SingleOrDefaultAsync(x => x.AthleteUserId == userId && x.Year == year, ct);
    }

    private static LetterState StateOf(Letter? letter, int year, DateTime nowUtc) => letter switch
    {
        { IsSealed: true } when letter.IsOpen(nowUtc) => LetterState.Open,
        { IsSealed: true } => LetterState.Sealed,
        _ when nowUtc >= LetterCalendar.WriteDeadlineUtc(year) => LetterState.Closed,
        null => LetterState.NotStarted,
        _ => LetterState.Draft
    };

    private static async Task<MyLetterResponse> MineAsync(
        Letter? letter, LetterSettings settings, bool enabled, IObjectStorage storage, StorageOptions options,
        DateTime nowUtc)
    {
        var year = settings.Year;
        var state = StateOf(letter, year, nowUtc);
        var readable = letter is not null && state is LetterState.Draft or LetterState.Open;
        var filled = letter is null ? 0 : LetterCalendar.FilledMonths(letter, nowUtc);

        return new MyLetterResponse(
            enabled,
            year,
            state,
            enabled && state is LetterState.NotStarted or LetterState.Draft,
            LetterCalendar.WriteDeadlineUtc(year),
            readable ? letter!.Body : null,
            readable ? await PhotosAsync(letter!.PhotoKeys, storage, options) : [],
            letter?.SealedAtUtc,
            letter?.OpensAtUtc,
            filled,
            state == LetterState.Open ? 0 : LetterCalendar.Months - filled,
            state == LetterState.Open && letter!.FirstOpenedAtUtc is null,
            settings.DemoSpan is not null || letter?.DemoClock == true,
            letter?.UpdatedAtUtc);
    }

    private static async Task<IReadOnlyList<LetterPhotoResponse>> PhotosAsync(
        IReadOnlyList<string> keys, IObjectStorage storage, StorageOptions options)
    {
        var photos = new List<LetterPhotoResponse>(keys.Count);
        foreach (var key in keys)
        {
            string? url = null;
            try
            {
                url = (await storage.PresignDownloadAsync(key, options.DownloadUrlLifetime)).Url;
            }
            catch (StorageUnavailableException)
            {
                // The letter still loads without its photos.
            }

            photos.Add(new LetterPhotoResponse(key, url));
        }

        return photos;
    }

    private static async Task RemovePhotoAsync(IObjectStorage storage, string key, ILoggerFactory loggers, CancellationToken ct)
    {
        try
        {
            await storage.DeleteAsync(key, ct);
        }
        catch (StorageUnavailableException ex)
        {
            // An orphaned photo costs a few kilobytes; failing the save over it would cost the letter.
            loggers.CreateLogger(typeof(LetterEndpoints)).LogWarning(ex, "Could not delete letter photo {Key}", key);
        }
    }
}
