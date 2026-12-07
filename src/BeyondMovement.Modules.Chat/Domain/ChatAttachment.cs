namespace BeyondMovement.Modules.Chat.Domain;

public enum ChatAttachmentKind { Voice, Image }

public enum ChatAttachmentStatus
{
    /// <summary>An upload URL was issued; the object may or may not have arrived.</summary>
    Pending,

    /// <summary>Verified and attached to a message.</summary>
    Committed,

    /// <summary>Hidden from every read; its object is being removed.</summary>
    Deleting
}

/// <summary>
/// A voice note or photo in a conversation, uploaded straight to private object storage.
/// <para>
/// The same two-phase pattern as session note images: the API issues a pre-signed PUT for a key
/// it chose, the device uploads, and sending the message verifies the object — size, type and
/// the file's real signature — before anyone can see it. The bucket is private; every read is a
/// short-lived pre-signed GET issued after an ownership check.
/// </para>
/// </summary>
public sealed class ChatAttachment
{
    public const string KeyPrefix = "chat/";
    public const int MaxStorageKeyLength = 200;
    public const int SignatureLength = 12;

    /// <summary>Five minutes (A-14). The recorder stops itself there rather than failing at upload.</summary>
    public const int MaxVoiceDurationMs = 5 * 60 * 1000;

    /// <summary>
    /// Amplitude samples captured while recording, 0–255, so the receiver draws the waveform
    /// without downloading the audio (architecture 4.8).
    /// </summary>
    public const int MaxWaveformSamples = 64;

    public static readonly IReadOnlySet<string> ImageTypes =
        new HashSet<string>(StringComparer.Ordinal) { "image/jpeg", "image/png", "image/webp" };

    /// <summary>
    /// What browsers' MediaRecorder actually produces: Safari records <c>audio/mp4</c> (AAC),
    /// Chrome and Firefox <c>audio/webm</c> or <c>audio/ogg</c> (Opus).
    /// </summary>
    public static readonly IReadOnlySet<string> VoiceTypes =
        new HashSet<string>(StringComparer.Ordinal) { "audio/mp4", "audio/webm", "audio/ogg", "audio/mpeg", "audio/aac" };

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ConversationId { get; private set; }
    public Guid UploadedByUserId { get; private set; }
    public ChatAttachmentKind Kind { get; private set; }
    public string ContentType { get; private set; } = null!;
    public long DeclaredSizeBytes { get; private set; }
    public long? SizeBytes { get; private set; }
    public string StorageKey { get; private set; } = null!;
    public ChatAttachmentStatus Status { get; private set; }

    /// <summary>Voice notes only: length in milliseconds, as the recorder measured it.</summary>
    public int? DurationMs { get; private set; }

    /// <summary>Voice notes only: up to 64 amplitude samples.</summary>
    public byte[]? Waveform { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UploadExpiresAtUtc { get; private set; }
    public DateTime? CommittedAtUtc { get; private set; }
    public DateTime? DeletionRequestedAtUtc { get; private set; }
    public uint Version { get; private set; }

    private ChatAttachment() { }   // EF Core

    public static ChatAttachment Request(Guid conversationId, Guid uploadedByUserId, ChatAttachmentKind kind,
        string contentType, long declaredSizeBytes, DateTime nowUtc, DateTime uploadExpiresAtUtc)
    {
        if (!IsSupported(kind, contentType))
            throw new ArgumentException($"{contentType} is not a supported {kind} type.", nameof(contentType));

        var attachment = new ChatAttachment
        {
            ConversationId = conversationId,
            UploadedByUserId = uploadedByUserId,
            Kind = kind,
            ContentType = contentType,
            DeclaredSizeBytes = declaredSizeBytes,
            Status = ChatAttachmentStatus.Pending,
            CreatedAtUtc = nowUtc,
            UploadExpiresAtUtc = uploadExpiresAtUtc
        };

        // Date-partitioned, so listings stay small and lifecycle rules are simple (architecture 9.6).
        var folder = kind == ChatAttachmentKind.Voice ? "voice" : "images";
        attachment.StorageKey =
            $"{KeyPrefix}{conversationId:D}/{folder}/{nowUtc:yyyy}/{nowUtc:MM}/{attachment.Id:D}.{ExtensionFor(contentType)}";

        return attachment;
    }

    /// <summary>
    /// Lower-cased media type with any parameters removed: <c>audio/webm;codecs=opus</c> is
    /// <c>audio/webm</c>. Storage is given exactly this, so the client must PUT exactly this.
    /// </summary>
    public static string? Normalize(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        var semicolon = contentType.IndexOf(';');
        var bare = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim().ToLowerInvariant();
        return bare switch
        {
            "audio/x-m4a" or "audio/m4a" => "audio/mp4",
            "image/jpg" => "image/jpeg",
            _ => bare
        };
    }

    public static bool IsSupported(ChatAttachmentKind kind, string? contentType) =>
        contentType is not null && (kind == ChatAttachmentKind.Voice ? VoiceTypes : ImageTypes).Contains(contentType);

    public static string ExtensionFor(string contentType) => contentType switch
    {
        "image/jpeg" => "jpg",
        "image/png" => "png",
        "image/webp" => "webp",
        "audio/mp4" => "m4a",
        "audio/webm" => "webm",
        "audio/ogg" => "ogg",
        "audio/mpeg" => "mp3",
        "audio/aac" => "aac",
        _ => throw new ArgumentOutOfRangeException(nameof(contentType), contentType, "Not a supported chat type.")
    };

    /// <summary>
    /// Whether the first bytes are really a file of <paramref name="contentType"/>. The declared
    /// type is never trusted on its own.
    /// </summary>
    public static bool SignatureMatches(string contentType, ReadOnlySpan<byte> h) => contentType switch
    {
        "image/jpeg" => h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF,
        "image/png" => h.Length >= 8
            && h[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/webp" => h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8),

        // ISO base media (MP4/M4A): a box size, then "ftyp".
        "audio/mp4" => h.Length >= 8 && h[4..8].SequenceEqual("ftyp"u8),

        // Matroska/WebM: the EBML magic number.
        "audio/webm" => h.Length >= 4 && h[..4].SequenceEqual((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]),

        "audio/ogg" => h.Length >= 4 && h[..4].SequenceEqual("OggS"u8),

        // MP3: an ID3 tag, or straight into an MPEG frame sync.
        "audio/mpeg" => h.Length >= 3 && (h[..3].SequenceEqual("ID3"u8) || (h[0] == 0xFF && (h[1] & 0xE0) == 0xE0)),

        // Raw AAC in ADTS frames: a 12-bit sync word, layer 0.
        "audio/aac" => h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xF6) == 0xF0,

        _ => false
    };

    /// <summary>Verified and attached to a message. Voice notes carry their duration and waveform.</summary>
    public void Commit(long verifiedSizeBytes, int? durationMs, byte[]? waveform, DateTime nowUtc)
    {
        if (Status != ChatAttachmentStatus.Pending)
            throw new InvalidOperationException($"Only a pending attachment can be committed, not {Status}.");

        if (Kind == ChatAttachmentKind.Voice)
        {
            if (durationMs is not > 0 || durationMs > MaxVoiceDurationMs)
                throw new ArgumentOutOfRangeException(nameof(durationMs));
            if (waveform is { Length: > MaxWaveformSamples })
                throw new ArgumentOutOfRangeException(nameof(waveform));

            DurationMs = durationMs;
            Waveform = waveform is { Length: > 0 } ? waveform : null;
        }

        SizeBytes = verifiedSizeBytes;
        CommittedAtUtc = nowUtc;
        Status = ChatAttachmentStatus.Committed;
    }

    public void MarkForDeletion(DateTime nowUtc)
    {
        if (Status == ChatAttachmentStatus.Deleting) return;
        Status = ChatAttachmentStatus.Deleting;
        DeletionRequestedAtUtc = nowUtc;
    }
}
