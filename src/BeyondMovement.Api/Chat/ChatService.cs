using BeyondMovement.Api.Notifications;
using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Chat;
using BeyondMovement.Modules.Chat.Contracts;
using BeyondMovement.Modules.Chat.Domain;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Notifications.Domain;
using BeyondMovement.Modules.Notifications.Features;
using BeyondMovement.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Api.Chat;

/// <summary>Who is asking, from the token. Never from a request body.</summary>
public sealed record ChatCaller(Guid UserId, Guid CoachId, ChatParticipant Role);

public sealed class ChatOptions
{
    public const string SectionName = "Chat";

    /// <summary>
    /// How long a new message waits before it is pushed. If the recipient reads it first — they
    /// had the conversation open — no push is sent (architecture 9.8).
    /// </summary>
    public int PushDelaySeconds { get; set; } = 10;
}

/// <summary>
/// Coach ↔ athlete chat. Spans Chat, Identity (names), object storage and Notifications, so it
/// lives in the composition root.
/// <para>
/// <b>Access is checked before anything is read.</b> An Admin reaches only conversations of their
/// own athletes; an athlete reaches only their own. Anything else is a 404, never a 403, so a
/// guessed id reveals nothing.
/// </para>
/// <para>
/// <b>Delivery is pull.</b> Production's API Gateway cannot carry WebSockets, so an open thread
/// asks for messages after the last sequence it has every few seconds, and push covers a closed
/// app. The database is the truth either way; a live socket would only ever be an optimisation.
/// </para>
/// </summary>
public sealed class ChatService(
    AppDbContext db,
    IObjectStorage storage,
    IOptions<StorageOptions> storageOptions,
    IOptions<ChatOptions> chatOptions,
    NotificationPublisher publisher,
    NotificationInbox inbox,
    IClock clock,
    ILogger<ChatService> logger)
{
    public const int DefaultPageSize = 30;
    public const int MaxPageSize = 100;

    /// <summary>As for session note images: a slow upload begun at the last second may finish late.</summary>
    public static readonly TimeSpan CompletionGrace = TimeSpan.FromMinutes(15);

    private StorageOptions Storage => storageOptions.Value;

    // =================================================================== access

    /// <summary>The Admin's conversation with one of their athletes, created on first use.</summary>
    public async Task<Result<Conversation>> ForAthleteAsync(ChatCaller admin, Guid athleteUserId, CancellationToken ct)
    {
        var athlete = await db.Users.AsNoTracking()
            .AnyAsync(x => x.Id == athleteUserId && x.Role == UserRole.Athlete && x.CoachId == admin.CoachId, ct);

        if (!athlete) return Result<Conversation>.Failure(ChatErrors.AthleteNotFound);

        return Result<Conversation>.Success(await OpenAsync(admin.CoachId, athleteUserId, ct));
    }

    /// <summary>The athlete's own conversation with their coach, created on first use.</summary>
    public async Task<Conversation> MineAsync(ChatCaller athlete, CancellationToken ct) =>
        await OpenAsync(athlete.CoachId, athlete.UserId, ct);

    /// <summary>A conversation the caller may see, or null.</summary>
    public Task<Conversation?> FindAsync(ChatCaller caller, Guid conversationId, CancellationToken ct) =>
        db.Conversations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == conversationId &&
            (caller.Role == ChatParticipant.Admin ? x.CoachId == caller.CoachId : x.AthleteUserId == caller.UserId), ct);

    /// <summary>
    /// Insert-if-absent, then read. Two first opens at once — both sides opening the thread at the
    /// same moment — meet at the unique index and end up with the same row.
    /// </summary>
    private async Task<Conversation> OpenAsync(Guid coachId, Guid athleteUserId, CancellationToken ct)
    {
        var existing = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(x => x.AthleteUserId == athleteUserId, ct);
        if (existing is not null) return existing;

        var fresh = Conversation.Open(coachId, athleteUserId, clock.UtcNow);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Conversations" ("Id", "CoachId", "AthleteUserId", "AdminUnreadCount", "AthleteUnreadCount", "CreatedAtUtc")
            VALUES ({fresh.Id}, {coachId}, {athleteUserId}, 0, 0, {fresh.CreatedAtUtc})
            ON CONFLICT ("AthleteUserId") DO NOTHING
            """, ct);

        return await db.Conversations.AsNoTracking().SingleAsync(x => x.AthleteUserId == athleteUserId, ct);
    }

    // ==================================================================== reads

    public async Task<ConversationResponse> DescribeAsync(ChatCaller caller, Conversation c, CancellationToken ct)
    {
        var counterpartId = caller.Role == ChatParticipant.Admin ? c.AthleteUserId : c.CoachId;
        var name = await db.Users.AsNoTracking().Where(x => x.Id == counterpartId)
            .Select(x => new { x.FullName, x.Email }).SingleAsync(ct);

        return ToResponse(c, caller.Role, NotificationAudience.DisplayName(name.FullName, name.Email));
    }

    /// <summary>The Admin's conversations that have at least one message, most recent first.</summary>
    public async Task<IReadOnlyList<ConversationResponse>> ListForAdminAsync(ChatCaller admin, CancellationToken ct)
    {
        var rows = await (
            from c in db.Conversations.AsNoTracking()
            join u in db.Users.AsNoTracking() on c.AthleteUserId equals u.Id
            where c.CoachId == admin.CoachId && c.LastMessageAtUtc != null
            orderby c.LastMessageAtUtc descending
            select new { Conversation = c, u.FullName, u.Email }).ToListAsync(ct);

        return [.. rows.Select(r => ToResponse(r.Conversation, ChatParticipant.Admin,
            NotificationAudience.DisplayName(r.FullName, r.Email)))];
    }

    public async Task<Result<ChatMessagePageResponse>> MessagesAsync(
        ChatCaller caller, Conversation c, long? before, long? after, int limit, CancellationToken ct)
    {
        if ((before is not null && after is not null) || before < 0 || after < 0)
            return Result<ChatMessagePageResponse>.Failure(ChatErrors.InvalidCursor);

        limit = Math.Clamp(limit <= 0 ? DefaultPageSize : limit, 1, MaxPageSize);
        var query = db.ChatMessages.AsNoTracking().Where(x => x.ConversationId == c.Id);

        List<ChatMessage> page;
        bool hasMore;

        if (after is { } from)
        {
            page = await query.Where(x => x.Sequence > from).OrderBy(x => x.Sequence).Take(limit + 1).ToListAsync(ct);
            hasMore = page.Count > limit;
            if (hasMore) page.RemoveAt(page.Count - 1);
        }
        else
        {
            if (before is { } upTo) query = query.Where(x => x.Sequence < upTo);
            page = await query.OrderByDescending(x => x.Sequence).Take(limit + 1).ToListAsync(ct);
            hasMore = page.Count > limit;
            if (hasMore) page.RemoveAt(page.Count - 1);
            page.Reverse();
        }

        var readUpTo = await db.ChatMessages.AsNoTracking()
            .Where(x => x.ConversationId == c.Id && x.SenderUserId == caller.UserId && x.ReadAtUtc != null)
            .MaxAsync(x => (long?)x.Sequence, ct);

        return Result<ChatMessagePageResponse>.Success(
            new ChatMessagePageResponse(await RenderAsync(page, ct), hasMore, readUpTo));
    }

    /// <summary>Both badge counts, for app start and every resume.</summary>
    public async Task<BadgeCountsResponse> BadgesAsync(ChatCaller caller, CancellationToken ct)
    {
        var messages = caller.Role == ChatParticipant.Admin
            ? await db.Conversations.AsNoTracking().Where(x => x.CoachId == caller.CoachId).SumAsync(x => x.AdminUnreadCount, ct)
            : await db.Conversations.AsNoTracking().Where(x => x.AthleteUserId == caller.UserId)
                .Select(x => x.AthleteUnreadCount).SingleOrDefaultAsync(ct);

        return new BadgeCountsResponse(await inbox.UnreadCountAsync(caller.UserId, ct), messages);
    }

    // ==================================================================== send

    /// <returns>The message, and whether it was already stored (a retry).</returns>
    public async Task<Result<(ChatMessageResponse Message, bool Duplicate)>> SendAsync(
        ChatCaller caller, Guid conversationId, SendChatMessageRequest request, CancellationToken ct)
    {
        var shape = Validate(request);
        if (shape is not null) return Failure(shape);

        var now = clock.UtcNow;
        ChatMessage message;
        Conversation conversation;
        int recipientUnreadBefore;

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // The per-conversation lock: sends commit one at a time, so sequence is commit order.
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "Conversations" WHERE "Id" = {conversationId} FOR UPDATE""", ct);

            conversation = await db.Conversations.SingleAsync(x => x.Id == conversationId, ct);

            var prior = await db.ChatMessages.AsNoTracking().SingleOrDefaultAsync(
                x => x.ConversationId == conversationId && x.ClientMessageId == request.ClientMessageId, ct);

            if (prior is not null)
            {
                await transaction.RollbackAsync(ct);
                return SameMessage(prior, caller, request)
                    ? Result<(ChatMessageResponse, bool)>.Success(((await RenderAsync([prior], ct))[0], true))
                    : Failure(ChatErrors.ClientMessageIdReused);
            }

            if (request.Kind == ChatMessageKind.Text)
            {
                message = ChatMessage.CreateText(conversationId, caller.UserId, caller.Role,
                    request.ClientMessageId, request.Text!.Trim(), now);
            }
            else
            {
                var attachment = await db.ChatAttachments.SingleOrDefaultAsync(x =>
                    x.Id == request.AttachmentId && x.ConversationId == conversationId
                    && x.UploadedByUserId == caller.UserId && x.Status == ChatAttachmentStatus.Pending, ct);

                if (attachment is null || IsAbandoned(attachment, now))
                {
                    await transaction.RollbackAsync(ct);
                    return Failure(ChatErrors.AttachmentNotFound);
                }

                var expected = request.Kind == ChatMessageKind.Voice ? ChatAttachmentKind.Voice : ChatAttachmentKind.Image;
                if (attachment.Kind != expected)
                {
                    await transaction.RollbackAsync(ct);
                    return Failure(ChatErrors.AttachmentKindMismatch);
                }

                var problem = await VerifyAsync(attachment, ct);
                if (problem is not null)
                {
                    await transaction.RollbackAsync(ct);
                    if (problem != ChatErrors.UploadNotFinished) await DiscardAsync(attachment.Id, ct);
                    return Failure(problem);
                }

                attachment.Commit(attachment.DeclaredSizeBytes, request.DurationMs,
                    request.Waveform is null ? null : [.. request.Waveform.Select(v => (byte)v)], now);

                message = ChatMessage.CreateWithAttachment(conversationId, caller.UserId, caller.Role,
                    request.ClientMessageId, attachment, now);
            }

            db.ChatMessages.Add(message);
            recipientUnreadBefore = conversation.Append(message);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // After commit, so a notification never describes a message that rolled back — and not
        // cancellable by the request: the message is stored, so a client that disconnects now
        // must not leave its burst without a notification (the counter already says unread).
        if (recipientUnreadBefore == 0) await NotifyAsync(caller, conversation, message, CancellationToken.None);

        return Result<(ChatMessageResponse, bool)>.Success(((await RenderAsync([message], ct))[0], false));
    }

    private static Error? Validate(SendChatMessageRequest r)
    {
        if (r.ClientMessageId == Guid.Empty) return ChatErrors.ClientMessageIdRequired;

        if (r.Kind == ChatMessageKind.Text)
        {
            if (string.IsNullOrWhiteSpace(r.Text) || r.AttachmentId is not null) return ChatErrors.EmptyMessage;
            if (r.Text.Trim().Length > ChatMessage.MaxTextLength) return ChatErrors.MessageTooLong;
            return null;
        }

        if (r.AttachmentId is null || !string.IsNullOrEmpty(r.Text)) return ChatErrors.AttachmentKindMismatch;

        if (r.Kind == ChatMessageKind.Voice)
        {
            if (r.DurationMs is not > 0 || r.DurationMs > ChatAttachment.MaxVoiceDurationMs) return ChatErrors.InvalidVoiceDuration;
            if (r.Waveform is { } w && (w.Count > ChatAttachment.MaxWaveformSamples || w.Any(v => v is < 0 or > 255)))
                return ChatErrors.InvalidWaveform;
        }

        return null;
    }

    private static bool SameMessage(ChatMessage prior, ChatCaller caller, SendChatMessageRequest r) =>
        prior.SenderUserId == caller.UserId && prior.Kind == r.Kind &&
        (r.Kind == ChatMessageKind.Text ? prior.Text == r.Text?.Trim() : prior.AttachmentId == r.AttachmentId);

    private async Task<Error?> VerifyAsync(ChatAttachment attachment, CancellationToken ct)
    {
        var info = await storage.GetInfoAsync(attachment.StorageKey, ct);
        if (info is null) return ChatErrors.UploadNotFinished;

        if (info.SizeBytes <= 0 || info.SizeBytes != attachment.DeclaredSizeBytes)
            return ChatErrors.UploadInvalid("The uploaded file is not the size that was declared.");

        if (ChatAttachment.Normalize(info.ContentType) != attachment.ContentType)
            return ChatErrors.UploadInvalid("The uploaded file is not the type that was declared.");

        var header = await storage.ReadPrefixAsync(attachment.StorageKey, ChatAttachment.SignatureLength, ct);
        if (!ChatAttachment.SignatureMatches(attachment.ContentType, header))
            return ChatErrors.UploadInvalid("The uploaded file is not a valid file of the declared type.");

        return null;
    }

    private async Task NotifyAsync(ChatCaller sender, Conversation c, ChatMessage message, CancellationToken ct)
    {
        var senderName = await db.Users.AsNoTracking().Where(x => x.Id == sender.UserId)
            .Select(x => new { x.FullName, x.Email }).SingleAsync(ct);

        var toAthlete = sender.Role == ChatParticipant.Admin;

        await publisher.PublishAsync(new NotificationDraft(
            toAthlete ? c.AthleteUserId : c.CoachId,
            NotificationType.ChatMessage,
            $"New message from {NotificationAudience.DisplayName(senderName.FullName, senderName.Email)}",
            message.Preview(100),
            toAthlete ? NotificationLinks.AthleteConversation : NotificationLinks.AdminConversation(c.AthleteUserId),
            c.Id,
            $"chat:{c.Id}:{message.Id}",
            TimeSpan.FromSeconds(Math.Max(0, chatOptions.Value.PushDelaySeconds))), ct);
    }

    // ==================================================================== read

    /// <summary>
    /// The caller has seen the conversation up to <paramref name="upToSequence"/>. Messages from
    /// the other side up to there become read, the caller's unread count drops to what is left,
    /// and — once nothing is left — the conversation's message notifications are marked read too.
    /// </summary>
    public async Task<ConversationResponse> MarkReadAsync(ChatCaller caller, Guid conversationId, long upToSequence,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        Conversation conversation;

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "Conversations" WHERE "Id" = {conversationId} FOR UPDATE""", ct);

            conversation = await db.Conversations.SingleAsync(x => x.Id == conversationId, ct);
            var fromOtherSide = db.ChatMessages.Where(x => x.ConversationId == conversationId && x.SenderRole != caller.Role);

            await fromOtherSide.Where(x => x.Sequence <= upToSequence && x.ReadAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadAtUtc, now), ct);

            var remaining = await fromOtherSide.CountAsync(x => x.ReadAtUtc == null, ct);
            conversation.MarkReadBy(caller.Role, remaining);

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Only notifications that existed when the read began: a message that arrives straight
        // after this commit starts a new burst, and its notification must stay unread and pushed.
        if (conversation.UnreadFor(caller.Role) == 0)
            await inbox.MarkSubjectReadAsync(caller.UserId, conversationId, now, ct);

        return await DescribeAsync(caller, conversation, ct);
    }

    // ================================================================== upload

    public async Task<Result<ChatUploadResponse>> RequestUploadAsync(
        ChatCaller caller, Guid conversationId, RequestChatUploadRequest request, CancellationToken ct)
    {
        var contentType = ChatAttachment.Normalize(request.ContentType);

        if (!ChatAttachment.IsSupported(request.Kind, contentType))
            return Result<ChatUploadResponse>.Failure(ChatErrors.UnsupportedAttachmentType);

        if (request.SizeBytes <= 0 || request.SizeBytes > Storage.MaxImageBytes)
            return Result<ChatUploadResponse>.Failure(ChatErrors.AttachmentTooLarge(Storage.MaxImageBytes));

        var now = clock.UtcNow;
        var attachment = ChatAttachment.Request(conversationId, caller.UserId, request.Kind, contentType!,
            request.SizeBytes, now, now.Add(Storage.UploadUrlLifetime));

        // Signed before anything is saved: if storage is unreachable nothing is recorded.
        var upload = await storage.PresignUploadAsync(attachment.StorageKey, attachment.ContentType, Storage.UploadUrlLifetime);

        db.ChatAttachments.Add(attachment);
        await db.SaveChangesAsync(ct);

        return Result<ChatUploadResponse>.Success(new ChatUploadResponse(
            attachment.Id, upload.Url, "PUT",
            new Dictionary<string, string> { ["Content-Type"] = attachment.ContentType },
            upload.ExpiresAtUtc, Storage.MaxImageBytes));
    }

    /// <summary>A pending upload whose completion window has closed. It can never be sent.</summary>
    public static bool IsAbandoned(ChatAttachment a, DateTime nowUtc) =>
        a.Status == ChatAttachmentStatus.Pending && nowUtc > a.UploadExpiresAtUtc + CompletionGrace;

    /// <summary>Marks a rejected upload for deletion and removes its object now if storage allows.</summary>
    private async Task DiscardAsync(Guid attachmentId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var row = await db.ChatAttachments.SingleOrDefaultAsync(x => x.Id == attachmentId, ct);
        if (row is null) return;

        row.MarkForDeletion(clock.UtcNow);
        await db.SaveChangesAsync(ct);

        try
        {
            await storage.DeleteAsync(row.StorageKey, ct);
            db.ChatAttachments.Remove(row);
            await db.SaveChangesAsync(ct);
        }
        catch (StorageUnavailableException)
        {
            logger.LogWarning("Could not delete rejected chat upload {AttachmentId}; left for cleanup", row.Id);
        }
    }

    // ================================================================= helpers

    private async Task<IReadOnlyList<ChatMessageResponse>> RenderAsync(IReadOnlyList<ChatMessage> messages, CancellationToken ct)
    {
        var ids = messages.Where(x => x.AttachmentId is not null).Select(x => x.AttachmentId!.Value).ToArray();
        var attachments = ids.Length == 0
            ? new Dictionary<Guid, ChatAttachment>()
            : await db.ChatAttachments.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);

        var result = new List<ChatMessageResponse>(messages.Count);
        foreach (var m in messages)
        {
            ChatAttachmentResponse? rendered = null;
            if (m.AttachmentId is { } aid && attachments.TryGetValue(aid, out var a))
                rendered = await SignAsync(a);

            result.Add(new ChatMessageResponse(m.Id, m.ConversationId, m.Sequence, m.SenderUserId, m.SenderRole,
                m.ClientMessageId, m.Kind, m.Text, rendered, m.SentAtUtc, m.ReadAtUtc));
        }

        return result;
    }

    /// <summary>
    /// A fresh download URL. When storage is unreachable the message still renders, with no URL —
    /// a conversation must never become unreadable because one photo cannot be fetched.
    /// </summary>
    private async Task<ChatAttachmentResponse> SignAsync(ChatAttachment a)
    {
        PresignedUrl? url = null;
        try { url = await storage.PresignDownloadAsync(a.StorageKey, Storage.DownloadUrlLifetime); }
        catch (StorageUnavailableException) { logger.LogWarning("Could not sign chat attachment {AttachmentId}", a.Id); }

        return new ChatAttachmentResponse(a.Id, a.Kind, a.ContentType, a.SizeBytes ?? a.DeclaredSizeBytes, a.DurationMs,
            a.Waveform?.Select(b => (int)b).ToArray(), url?.Url, url?.ExpiresAtUtc);
    }

    private static ConversationResponse ToResponse(Conversation c, ChatParticipant viewer, string counterpartName) => new(
        c.Id, c.AthleteUserId, counterpartName, c.UnreadFor(viewer), c.LastMessageAtUtc, c.LastMessagePreview, c.LastMessageFrom);

    private static Result<(ChatMessageResponse, bool)> Failure(Error error) => Result<(ChatMessageResponse, bool)>.Failure(error);
}
