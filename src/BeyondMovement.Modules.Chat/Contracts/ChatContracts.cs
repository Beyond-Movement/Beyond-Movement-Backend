using BeyondMovement.Modules.Chat.Domain;

namespace BeyondMovement.Modules.Chat.Contracts;

/// <summary>A conversation as one side sees it.</summary>
/// <param name="CounterpartName">The other person: the athlete's name for the Admin, the coach's for the athlete.</param>
/// <param name="UnreadCount">Messages from the other side this caller has not read.</param>
public sealed record ConversationResponse(
    Guid Id,
    Guid AthleteUserId,
    string CounterpartName,
    int UnreadCount,
    DateTime? LastMessageAtUtc,
    string? LastMessagePreview,
    ChatParticipant? LastMessageFrom);

/// <param name="Url">
/// A short-lived pre-signed GET for the file. Fetch it without the API's Authorization header.
/// It expires at <see cref="UrlExpiresAtUtc"/>; re-read the messages for a fresh one. Null when
/// storage could not be reached — show the message with the file unavailable and try again later.
/// </param>
public sealed record ChatAttachmentResponse(
    Guid Id,
    ChatAttachmentKind Kind,
    string ContentType,
    long SizeBytes,
    int? DurationMs,
    IReadOnlyList<int>? Waveform,
    string? Url,
    DateTime? UrlExpiresAtUtc);

public sealed record ChatMessageResponse(
    Guid Id,
    Guid ConversationId,
    long Sequence,
    Guid SenderUserId,
    ChatParticipant SenderRole,
    Guid ClientMessageId,
    ChatMessageKind Kind,
    string? Text,
    ChatAttachmentResponse? Attachment,
    DateTime SentAtUtc,
    DateTime? ReadAtUtc);

/// <summary>
/// Messages in sequence order, oldest first.
/// </summary>
/// <param name="HasMore">
/// Reading backwards (<c>before</c>): whether older messages exist. Reading forwards (<c>after</c>):
/// whether more new messages exist than fitted in this page — ask again straight away.
/// </param>
/// <param name="CounterpartReadUpTo">
/// The highest sequence of this caller's own messages that the other side has read, or null if
/// none. Drives the "Seen" marker without re-sending every message.
/// </param>
public sealed record ChatMessagePageResponse(
    IReadOnlyList<ChatMessageResponse> Items,
    bool HasMore,
    long? CounterpartReadUpTo);

/// <summary>
/// Send a message. A text message carries <c>text</c>; a voice note or photo carries the
/// <c>attachmentId</c> of a finished upload (and, for voice, <c>durationMs</c> and optionally
/// <c>waveform</c>).
/// </summary>
public sealed record SendChatMessageRequest(
    Guid ClientMessageId,
    ChatMessageKind Kind,
    string? Text,
    Guid? AttachmentId,
    int? DurationMs,
    IReadOnlyList<int>? Waveform);

public sealed record MarkConversationReadRequest(long UpToSequence);

public sealed record RequestChatUploadRequest(ChatAttachmentKind Kind, string ContentType, long SizeBytes);

/// <param name="RequiredHeaders">Send exactly these headers with the PUT, and nothing else from the API.</param>
public sealed record ChatUploadResponse(
    Guid AttachmentId,
    string UploadUrl,
    string UploadMethod,
    IReadOnlyDictionary<string, string> RequiredHeaders,
    DateTime UploadUrlExpiresAtUtc,
    long MaxSizeBytes);

/// <summary>Both badge counts in one read, for app start and every resume.</summary>
public sealed record BadgeCountsResponse(int UnreadNotifications, int UnreadMessages);
