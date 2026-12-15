using System.Security.Claims;
using BeyondMovement.Api.Chat;
using BeyondMovement.Modules.Chat;
using BeyondMovement.Modules.Chat.Contracts;
using BeyondMovement.Modules.Chat.Domain;
using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Services;

namespace BeyondMovement.Api.Endpoints;

/// <summary>
/// Coach ↔ athlete chat (spec 4.7). One conversation per athlete, text, voice notes and photos.
/// <para>
/// <b>There is no socket.</b> Production's API Gateway cannot carry WebSockets, so an open thread
/// polls <c>GET …/messages?after={last sequence}</c> every few seconds, badges refresh from
/// <c>GET /me/badges</c>, and push reaches a closed app.
/// </para>
/// </summary>
public static class ChatEndpoints
{
    private const string ProblemJson = "application/problem+json";

    public static IEndpointRouteBuilder MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var chat = app.MapGroup("/api/v1/chat").WithTags("Chat").RequireAuthorization();

        chat.MapGet("/conversations", List)
            .RequireAuthorization("AdminOnly")
            .WithName("ListConversations")
            .WithSummary("The Admin's conversations that have messages, most recent first.")
            .WithDescription(
                "Each row has the athlete's name as counterpartName, the last message preview and the " +
                "Admin's unread count. An athlete with no messages yet is not listed — open their " +
                "conversation from their profile with GET /chat/conversations/athletes/{athleteUserId}.")
            .Produces<IReadOnlyList<ConversationResponse>>();

        chat.MapGet("/conversations/athletes/{athleteUserId:guid}", ForAthlete)
            .RequireAuthorization("AdminOnly")
            .WithName("GetConversationWithAthlete")
            .WithSummary("The Admin's conversation with one athlete, created on first open.")
            .WithDescription("athleteUserId is the athlete's user id, as in /athletes/{id}. 404 for an athlete who is not the caller's.")
            .Produces<ConversationResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        chat.MapGet("/conversation", Mine)
            .RequireAuthorization("AthleteOnly")
            .WithName("GetMyConversation")
            .WithSummary("The athlete's conversation with their coach, created on first open.")
            .Produces<ConversationResponse>();

        chat.MapGet("/conversations/{id:guid}", Get)
            .WithName("GetConversation")
            .WithSummary("One conversation the caller belongs to.")
            .Produces<ConversationResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        chat.MapGet("/conversations/{id:guid}/messages", Messages)
            .WithName("ListChatMessages")
            .WithSummary("Messages in sequence order, oldest first.")
            .WithDescription(
                "Three ways to read. No cursor: the latest page. before={sequence}: the page of older " +
                "messages before it (scrolling up); hasMore says whether more exist. after={sequence}: " +
                "messages newer than it (polling); hasMore means call again at once. Never both. limit " +
                "defaults to 30, max 100. Sequences increase in the order messages were stored, so polling " +
                "with the highest sequence you have never misses one. counterpartReadUpTo is the highest " +
                "sequence of the caller's own messages the other side has read, for a Seen marker. " +
                "Attachment urls are short-lived pre-signed GETs: fetch them without the Authorization " +
                "header, and re-read the page for fresh ones when they expire. A url is null when storage " +
                "is unreachable.")
            .Produces<ChatMessagePageResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        chat.MapPost("/conversations/{id:guid}/messages", Send)
            .WithName("SendChatMessage")
            .WithSummary("Send a message. Safe to retry.")
            .WithDescription(
                "clientMessageId is a UUID the device generates once per message, before the first try. " +
                "Re-sending the same clientMessageId returns the stored message with 200 instead of 201, " +
                "so a send that timed out can simply be repeated. Reusing one for a different message is " +
                "409 CHAT_CLIENT_MESSAGE_ID_REUSED. " +
                "kind Text: text, 1–4000 characters after trimming, no attachmentId. " +
                "kind Voice or Image: attachmentId of an upload from POST …/attachments, no text. Voice also " +
                "needs durationMs (1–300000) and may send waveform: up to 64 integers 0–255. The upload is " +
                "verified here — size, type and real file signature. 409 CHAT_ATTACHMENT_UPLOAD_PENDING: the " +
                "file has not arrived yet, retry once the PUT finishes. 422 CHAT_ATTACHMENT_UPLOAD_INVALID: " +
                "the file was wrong and has been discarded; upload it again.")
            .Produces<ChatMessageResponse>(StatusCodes.Status201Created)
            .Produces<ChatMessageResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status400BadRequest, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status409Conflict, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status422UnprocessableEntity, ProblemJson);

        chat.MapPost("/conversations/{id:guid}/read", Read)
            .WithName("MarkConversationRead")
            .WithSummary("The caller has seen the conversation up to a sequence.")
            .WithDescription(
                "Send the highest sequence on screen. Messages from the other side up to it become read, " +
                "the caller's unread count drops to what is left, and once it reaches 0 the conversation's " +
                "message notifications are marked read too. Returns the conversation.")
            .Produces<ConversationResponse>()
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson);

        chat.MapPost("/conversations/{id:guid}/attachments", Upload)
            .WithName("RequestChatUpload")
            .WithSummary("Get a pre-signed URL to upload a voice note or photo.")
            .WithDescription(
                "kind Voice: audio/mp4 (Safari's MediaRecorder; m4a), audio/webm, audio/ogg, audio/mpeg or " +
                "audio/aac. kind Image: image/jpeg, image/png or image/webp — downscale on the device first. " +
                "Parameters such as ;codecs=opus are dropped. sizeBytes is the exact size, at most " +
                "maxSizeBytes (10 MB). PUT the bytes to uploadUrl with exactly requiredHeaders and no " +
                "Authorization header, then send the message with attachmentId. The URL lasts 5 minutes; " +
                "an upload never sent is deleted within the hour.")
            .Produces<ChatUploadResponse>(StatusCodes.Status201Created)
            .Produces<ApiProblemDetails>(StatusCodes.Status404NotFound, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status413PayloadTooLarge, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status415UnsupportedMediaType, ProblemJson)
            .Produces<ApiProblemDetails>(StatusCodes.Status503ServiceUnavailable, ProblemJson);

        return app;
    }

    /// <summary>The caller's role, user id and coach, from the token.</summary>
    public static bool TryGetChatCaller(this ClaimsPrincipal principal, out ChatCaller caller)
    {
        caller = null!;
        if (!principal.TryGetIdentity(out var userId, out var coachId)) return false;

        // Only the coach and an athlete take part in chat. A parent, or a parent acting for their
        // child, never does: refused here as well as at the parent gate.
        var claimed = principal.FindFirstValue(TokenService.RoleClaim);
        if (principal.FindFirstValue(BeyondMovement.Api.Parents.ParentAccessMiddleware.ActingParentClaim) is not null
            || claimed is not (nameof(UserRole.Admin) or nameof(UserRole.Athlete)))
            return false;

        var role = claimed == nameof(UserRole.Admin) ? ChatParticipant.Admin : ChatParticipant.Athlete;

        caller = new ChatCaller(userId, coachId, role);
        return true;
    }

    private static async Task<IResult> List(ChatService chat, ClaimsPrincipal principal, CancellationToken ct) =>
        principal.TryGetChatCaller(out var caller)
            ? Results.Ok(await chat.ListForAdminAsync(caller, ct))
            : Results.Unauthorized();

    private static async Task<IResult> ForAthlete(
        Guid athleteUserId, ChatService chat, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        var conversation = await chat.ForAthleteAsync(caller, athleteUserId, ct);
        return conversation.IsSuccess
            ? Results.Ok(await chat.DescribeAsync(caller, conversation.Value, ct))
            : conversation.Error!.ToProblem(http);
    }

    private static async Task<IResult> Mine(ChatService chat, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        return Results.Ok(await chat.DescribeAsync(caller, await chat.MineAsync(caller, ct), ct));
    }

    private static async Task<IResult> Get(
        Guid id, ChatService chat, ClaimsPrincipal principal, HttpContext http, CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        var conversation = await chat.FindAsync(caller, id, ct);
        return conversation is null
            ? ChatErrors.ConversationNotFound.ToProblem(http)
            : Results.Ok(await chat.DescribeAsync(caller, conversation, ct));
    }

    private static async Task<IResult> Messages(
        Guid id, ChatService chat, ClaimsPrincipal principal, HttpContext http, CancellationToken ct,
        long? before = null, long? after = null, int limit = ChatService.DefaultPageSize)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        var conversation = await chat.FindAsync(caller, id, ct);
        if (conversation is null) return ChatErrors.ConversationNotFound.ToProblem(http);

        var page = await chat.MessagesAsync(caller, conversation, before, after, limit, ct);
        return page.IsSuccess ? Results.Ok(page.Value) : page.Error!.ToProblem(http);
    }

    private static async Task<IResult> Send(
        Guid id, SendChatMessageRequest request, ChatService chat, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        if (await chat.FindAsync(caller, id, ct) is null) return ChatErrors.ConversationNotFound.ToProblem(http);

        var result = await chat.SendAsync(caller, id, request, ct);
        if (result.IsFailure) return result.Error!.ToProblem(http);

        var (message, duplicate) = result.Value;
        return duplicate ? Results.Ok(message) : Results.Created($"/api/v1/chat/conversations/{id}/messages", message);
    }

    private static async Task<IResult> Read(
        Guid id, MarkConversationReadRequest request, ChatService chat, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        if (await chat.FindAsync(caller, id, ct) is null) return ChatErrors.ConversationNotFound.ToProblem(http);
        return Results.Ok(await chat.MarkReadAsync(caller, id, request.UpToSequence, ct));
    }

    private static async Task<IResult> Upload(
        Guid id, RequestChatUploadRequest request, ChatService chat, ClaimsPrincipal principal, HttpContext http,
        CancellationToken ct)
    {
        if (!principal.TryGetChatCaller(out var caller)) return Results.Unauthorized();
        if (await chat.FindAsync(caller, id, ct) is null) return ChatErrors.ConversationNotFound.ToProblem(http);

        var result = await chat.RequestUploadAsync(caller, id, request, ct);
        return result.IsSuccess
            ? Results.Created($"/api/v1/chat/conversations/{id}/attachments/{result.Value.AttachmentId}", result.Value)
            : result.Error!.ToProblem(http);
    }
}
