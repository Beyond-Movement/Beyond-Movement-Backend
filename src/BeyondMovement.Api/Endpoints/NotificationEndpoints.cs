using BeyondMovement.Api.Parents;
using System.Security.Claims;
using BeyondMovement.Api.Chat;
using BeyondMovement.Infrastructure.Push;
using BeyondMovement.Modules.Chat.Contracts;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Notifications;
using BeyondMovement.Modules.Notifications.Contracts;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Notifications.Features;
using BeyondMovement.SharedKernel;

namespace BeyondMovement.Api.Endpoints;

/// <summary>
/// The Notifications Centre, the user's notification switches, and Web Push device registration.
/// Both roles use the same routes; every one reads only the caller's own notifications.
/// </summary>
public static class NotificationEndpoints
{
    private const string ProblemJson = "application/problem+json";

    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications").WithTags("Notifications").RequireAuthorization().ParentAllowed();

        group.MapGet(string.Empty, List)
            .WithName("ListNotifications")
            .WithSummary("The caller's Notifications Centre, newest first.")
            .WithDescription(
                "Keyset-paged: pass the response's nextCursor as before to read older entries; nextCursor " +
                "is null at the end. limit defaults to 30, max 100. unreadCount is the badge count across " +
                "all pages. Cleared notifications are never returned. Each item's link is an app path for " +
                "the caller's role (e.g. /admin/schedule/{id} or /athlete/sessions/{id}) — navigate to it " +
                "as it is. type is one of: " + string.Join(", ", Enum.GetNames<NotificationType>()) + ".")
            .Produces<NotificationPageResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status401Unauthorized, ProblemJson);

        group.MapPost("/{id:guid}/read", MarkRead)
            .WithName("MarkNotificationRead")
            .WithSummary("Mark one notification read. Idempotent.")
            .WithDescription("Call when the user taps a notification, before navigating to its link.")
            .Produces<NotificationResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        group.MapPost("/read-all", ReadAll)
            .WithName("MarkAllNotificationsRead")
            .WithSummary("Mark every notification read (the three-dot menu's Mark all as read).")
            .Produces<NotificationCountResponse>();

        group.MapPost("/clear", ClearAll)
            .WithName("ClearAllNotifications")
            .WithSummary("Clear All: hide every notification from the Centre.")
            .WithDescription(
                "Confirm with the user first — the UI document requires it. Cleared notifications are not " +
                "deleted: they stop the same events notifying again, they just never appear in the Centre.")
            .Produces<NotificationCountResponse>();

        group.MapGet("/preferences", GetPreferences)
            .WithName("GetNotificationPreferences")
            .WithSummary("The caller's notification switches. A user who never changed them has all four on.")
            .Produces<NotificationPreferencesResponse>();

        group.MapPut("/preferences", PutPreferences)
            .WithName("UpdateNotificationPreferences")
            .WithSummary("Replace the caller's notification switches.")
            .WithDescription(
                "Full replacement: send the first three; todayRepliesEnabled is optional and, left out, keeps " +
                "its value. pushEnabled stops pushes to every device the user has, " +
                "emailEnabled stops notification emails (invitations and password resets are not " +
                "notifications and always send), sessionRemindersEnabled stops the 24-hour and 1-hour " +
                "session reminders altogether. todayRepliesEnabled is the coach's: on, she is told (Centre " +
                "and push, never email) when an athlete shares their first response of the day to Beyond " +
                "Movement Today; edits are not told. Nothing switches off the Notifications Centre itself.")
            .Produces<NotificationPreferencesResponse>();

        group.MapGet("/push/public-key", PublicKey)
            .WithName("GetPushPublicKey")
            .WithSummary("The VAPID public key the browser subscribes with.")
            .WithDescription(
                "Pass it, base64url-decoded, as applicationServerKey to PushManager.subscribe. " +
                "503 PUSH_UNAVAILABLE when this server has no VAPID keys: hide the push switch; " +
                "notifications still reach the Centre.")
            .Produces<PushConfigurationResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        group.MapPut("/push/subscription", Subscribe)
            .WithName("SavePushSubscription")
            .WithSummary("Register this browser for push. Idempotent.")
            .WithDescription(
                "Send PushSubscription.toJSON(): endpoint plus keys.p256dh and keys.auth. Call after every " +
                "sign-in and whenever the browser hands back a new subscription. A browser registered " +
                "for another user moves to the caller — the device belongs to whoever signed in on it.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson);

        group.MapPost("/push/unsubscribe", Unsubscribe)
            .WithName("DeletePushSubscription")
            .WithSummary("Stop pushing to this browser. Call before signing out.")
            .WithDescription("Only removes the subscription if it is the caller's. Succeeds whether or not it existed.")
            .Produces(StatusCodes.Status204NoContent);

        app.MapGet("/api/v1/me/badges", Badges)
            .WithTags("Notifications")
            .RequireAuthorization()
            .ParentAllowed()
            .WithName("GetBadgeCounts")
            .WithSummary("Unread notifications and unread chat messages, in one read.")
            .WithDescription(
                "For the bell and the Messages badge. Call at app start, on every return to the " +
                "foreground, and every 30 seconds or so while the app is open. For the Admin " +
                "unreadMessages is the total across all athletes; for an athlete it is their one conversation.")
            .Produces<BadgeCountsResponse>();

        return app;
    }

    private static async Task<IResult> List(
        NotificationInbox inbox, ClaimsPrincipal principal, HttpContext http, CancellationToken ct,
        string? before = null, int limit = NotificationInbox.DefaultPageSize)
    {
        if (!principal.TryGetUserId(out var userId)) return Results.Unauthorized();
        var page = await inbox.ListAsync(userId, before, limit, ct);
        return page.IsSuccess ? Results.Ok(page.Value) : page.Error!.ToProblem(http);
    }

    private static async Task<IResult> MarkRead(
        Guid id, NotificationInbox inbox, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetUserId(out var userId)) return Results.Unauthorized();
        var result = await inbox.MarkReadAsync(userId, id, ct);
        return result.IsSuccess ? Results.Ok(result.Value) : result.Error!.ToProblem(http);
    }

    private static async Task<IResult> ReadAll(NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct) =>
        principal.TryGetUserId(out var userId)
            ? Results.Ok(new NotificationCountResponse(await inbox.MarkAllReadAsync(userId, ct)))
            : Results.Unauthorized();

    private static async Task<IResult> ClearAll(NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct) =>
        principal.TryGetUserId(out var userId)
            ? Results.Ok(new NotificationCountResponse(await inbox.ClearAllAsync(userId, ct)))
            : Results.Unauthorized();

    private static async Task<IResult> GetPreferences(NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct) =>
        principal.TryGetUserId(out var userId)
            ? Results.Ok(await inbox.GetPreferencesAsync(userId, ct))
            : Results.Unauthorized();

    private static async Task<IResult> PutPreferences(
        UpdateNotificationPreferencesRequest request, NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct) =>
        principal.TryGetUserId(out var userId)
            ? Results.Ok(await inbox.UpdatePreferencesAsync(userId, request, ct))
            : Results.Unauthorized();

    private static IResult PublicKey(IWebPushSender push, HttpContext http) =>
        push.PublicKey is { } key
            ? Results.Ok(new PushConfigurationResponse(key))
            : NotificationErrors.PushUnavailable.ToProblem(http);

    private static async Task<IResult> Subscribe(
        SavePushSubscriptionRequest request, NotificationInbox inbox, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetUserId(out var userId)) return Results.Unauthorized();

        // Push services are always HTTPS. Anything else is not a browser's subscription, and the
        // API would be making requests to an address a client chose.
        var valid = Uri.TryCreate(request.Endpoint?.Trim(), UriKind.Absolute, out var endpoint)
                    && endpoint.Scheme == Uri.UriSchemeHttps
                    && request.Endpoint!.Length <= PushSubscription.MaxEndpointLength
                    && !string.IsNullOrWhiteSpace(request.Keys?.P256dh) && request.Keys.P256dh.Length <= PushSubscription.MaxKeyLength
                    && !string.IsNullOrWhiteSpace(request.Keys.Auth) && request.Keys.Auth.Length <= PushSubscription.MaxKeyLength;

        if (!valid) return NotificationErrors.InvalidSubscription.ToProblem(http);

        await inbox.SaveSubscriptionAsync(userId, request, http.Request.Headers.UserAgent.ToString(), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Unsubscribe(
        DeletePushSubscriptionRequest request, NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetUserId(out var userId)) return Results.Unauthorized();
        if (!string.IsNullOrWhiteSpace(request.Endpoint)) await inbox.DeleteSubscriptionAsync(userId, request.Endpoint, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Badges(
        ChatService chat, NotificationInbox inbox, ClaimsPrincipal principal, CancellationToken ct)
    {
        // A parent has no chat: only their own unread notifications.
        if (principal.IsParent() && principal.TryGetUserId(out var parentId))
            return Results.Ok(new BadgeCountsResponse(await inbox.UnreadCountAsync(parentId, ct), 0));

        return principal.TryGetChatCaller(out var caller)
            ? Results.Ok(await chat.BadgesAsync(caller, ct))
            : Results.Unauthorized();
    }
}

public sealed record NotificationCountResponse(int Updated);
