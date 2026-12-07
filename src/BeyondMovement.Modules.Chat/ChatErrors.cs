using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Chat;

/// <summary>The stable error codes the app switches on. Renaming one is a contract change.</summary>
public static class ChatErrors
{
    public static readonly Error ConversationNotFound =
        new("CONVERSATION_NOT_FOUND", "That conversation does not exist.", 404);

    public static readonly Error AthleteNotFound =
        new("ATHLETE_NOT_FOUND", "That athlete does not exist.", 404);

    public static readonly Error EmptyMessage =
        new("CHAT_MESSAGE_EMPTY", "A text message needs some text.", 400);

    public static readonly Error MessageTooLong =
        new("CHAT_MESSAGE_TOO_LONG", "A message can be at most 4000 characters.", 400);

    public static readonly Error AttachmentNotFound =
        new("CHAT_ATTACHMENT_NOT_FOUND",
            "That upload does not exist, has expired, or was already sent. Upload the file again.", 404);

    public static readonly Error AttachmentKindMismatch =
        new("CHAT_ATTACHMENT_KIND_MISMATCH", "The message kind does not match the uploaded file.", 400);

    public static readonly Error UnsupportedAttachmentType =
        new("CHAT_ATTACHMENT_TYPE_UNSUPPORTED",
            "Photos must be JPEG, PNG or WebP; voice notes MP4/M4A, WebM, Ogg, MP3 or AAC.", 415);

    public static Error AttachmentTooLarge(long max) =>
        new("CHAT_ATTACHMENT_TOO_LARGE", $"The file must be between 1 byte and {max} bytes.", 413);

    public static readonly Error InvalidVoiceDuration =
        new("CHAT_VOICE_DURATION_INVALID", "A voice note must be between 1 millisecond and 5 minutes long.", 400);

    public static readonly Error InvalidWaveform =
        new("CHAT_WAVEFORM_INVALID", "A waveform is at most 64 samples, each 0 to 255.", 400);

    public static Error UploadInvalid(string why) =>
        new("CHAT_ATTACHMENT_UPLOAD_INVALID", why, 422);

    public static readonly Error UploadNotFinished =
        new("CHAT_ATTACHMENT_UPLOAD_PENDING",
            "The file has not finished uploading yet. Retry the send once the upload completes.", 409);

    public static readonly Error ClientMessageIdReused =
        new("CHAT_CLIENT_MESSAGE_ID_REUSED",
            "That clientMessageId was already used for a different message in this conversation.", 409);

    public static readonly Error ClientMessageIdRequired =
        new("CHAT_CLIENT_MESSAGE_ID_REQUIRED", "clientMessageId must be a non-empty UUID.", 400);

    public static readonly Error InvalidCursor =
        new("INVALID_CURSOR", "Send either before or after, not both, as a sequence number of 0 or more.", 400);
}
