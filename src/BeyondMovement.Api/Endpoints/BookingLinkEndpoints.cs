using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Scheduling;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Contracts;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Endpoints;

/// <summary>
/// One of the coach's Calendly links, as her Booking links screen shows it.
/// <c>deliveryType</c> is always Online or FaceToFace: her choice, or for a new link a guess
/// from its locations (an address means face-to-face). <c>isNew</c> marks a link she has not
/// set up yet; it is not shown to athletes until she turns <c>showInApp</c> on.
/// </summary>
public sealed record BookingLinkResponse(
    string Id,
    string Name,
    int DurationMinutes,
    string SchedulingUrl,
    IReadOnlyList<BookableLocation> Locations,
    DeliveryType DeliveryType,
    bool ShowInApp,
    bool IsNew);

/// <summary>Both fields are required. deliveryType is Online or FaceToFace.</summary>
public sealed record UpdateBookingLinkRequest(bool? ShowInApp, DeliveryType? DeliveryType);

public static class BookingLinkEndpoints
{
    private const string ProblemJson = "application/problem+json";

    public static IEndpointRouteBuilder MapBookingLinkEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/scheduling/links").WithTags("Scheduling")
            .RequireAuthorization("AdminOnly");

        group.MapGet(string.Empty, List)
            .WithName("ListBookingLinks")
            .WithSummary("Every Calendly link the coach has, and whether athletes can book it in the app.")
            .WithDescription(
                "Admin only: her Booking links screen. Read fresh from Calendly on every call, so a " +
                "link she has just created or edited in Calendly appears straight away, and the " +
                "Book screen's copy is refreshed too. Only links active in Calendly are listed. " +
                "A link she has not set up yet comes back with isNew true and showInApp false. " +
                "503 CALENDLY_UNAVAILABLE when Calendly is not configured or not answering.")
            .Produces<IReadOnlyList<BookingLinkResponse>>()
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        group.MapPut("/{eventTypeId}", Update)
            .WithName("UpdateBookingLink")
            .WithSummary("Show or hide one Calendly link in the app, and say whether it is online or face-to-face.")
            .WithDescription(
                "eventTypeId is the id from GET /scheduling/links. Athletes and parents see the " +
                "change on their Book screen at once. Hiding a link only stops new bookings through " +
                "the app: sessions already booked through it keep syncing and can still be moved. " +
                "Turning a link on also starts a Calendly sync in the background, so bookings " +
                "already made through it reach the schedule. Returns the link as GET lists it. " +
                "400 DELIVERY_TYPE_INVALID unless deliveryType is Online or FaceToFace and " +
                "showInApp is given; 404 EVENT_TYPE_INVALID for a link Calendly does not have or " +
                "has paused; 503 CALENDLY_UNAVAILABLE when Calendly is not answering.")
            .Produces<BookingLinkResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status403Forbidden, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        return app;
    }

    private static async Task<IResult> List(ICalendlyClient calendly, BookingLinkCatalogue catalogue,
        HttpContext http, CancellationToken ct)
    {
        if (!catalogue.Configured) return SchedulingErrors.CalendlyUnavailable.ToProblem(http);
        IReadOnlyList<CalendlyEventType> types;
        try
        {
            calendly.ForgetEventTypes();
            types = await calendly.GetEventTypesAsync(ct);
        }
        catch (CalendlyApiException) { return SchedulingErrors.CalendlyUnavailable.ToProblem(http); }

        var known = await catalogue.AllAsync(ct);
        return Results.Ok(types.Where(x => x.Active)
            .Select(x => Describe(x, known.FirstOrDefault(k => BookingLinkCatalogue.SameUri(k.Uri, x.Uri))))
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

    private static async Task<IResult> Update(string eventTypeId, UpdateBookingLinkRequest request,
        ICalendlyClient calendly, BookingLinkCatalogue catalogue, AppDbContext db, IClock clock,
        ISchedulingJobScheduler jobs, HttpContext http, CancellationToken ct)
    {
        if (request.ShowInApp is not { } show || request.DeliveryType is not { } type || !BookingLink.IsBookableType(type))
            return SchedulingErrors.DeliveryTypeInvalid.ToProblem(http);
        if (!catalogue.Configured) return SchedulingErrors.CalendlyUnavailable.ToProblem(http);

        CalendlyEventType? link;
        try
        {
            link = (await calendly.GetEventTypesAsync(ct)).FirstOrDefault(x => x.Active &&
                string.Equals(BookingLinkCatalogue.IdOf(x.Uri), eventTypeId, StringComparison.OrdinalIgnoreCase));
        }
        catch (CalendlyApiException) { return SchedulingErrors.CalendlyUnavailable.ToProblem(http); }
        if (link is null) return SchedulingErrors.EventTypeInvalid.ToProblem(http);

        var now = clock.UtcNow;
        var saved = (await db.BookingLinks.ToListAsync(ct))
            .FirstOrDefault(x => BookingLinkCatalogue.SameUri(x.EventTypeUri, link.Uri));
        if (saved is null) db.BookingLinks.Add(BookingLink.Create(link.Uri, type, show, now));
        else saved.Update(type, show, now);
        await db.SaveChangesAsync(ct);

        if (show) jobs.EnqueueReconciliation();
        return Results.Ok(Describe(link, new BookingLinkSetting(link.Uri, type, show, Saved: true)));
    }

    private static BookingLinkResponse Describe(CalendlyEventType type, BookingLinkSetting? setting) => new(
        BookingLinkCatalogue.IdOf(type.Uri), type.Name, type.DurationMinutes, type.SchedulingUri,
        type.Locations.Select(l => new BookableLocation(l.Kind, l.Location)).ToArray(),
        setting is not null && BookingLink.IsBookableType(setting.DeliveryType) ? setting.DeliveryType : Guess(type),
        setting?.ShowInApp ?? false,
        IsNew: setting is null);

    private static DeliveryType Guess(CalendlyEventType type) =>
        type.Locations.Any(l => string.Equals(l.Kind, CalendlyLocations.Physical, StringComparison.OrdinalIgnoreCase))
            ? DeliveryType.FaceToFace : DeliveryType.Online;
}
