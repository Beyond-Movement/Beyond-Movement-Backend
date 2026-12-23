using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.Api.Storage;

/// <summary>
/// Pictures a client uploads straight to storage with a pre-signed URL, then names by key: shop
/// item pictures and letter photos. The key is only trusted once it is proven to be one this API
/// handed out, to exist, to be within the size limit, and to start like the image it claims to be.
/// </summary>
public static class UploadedImages
{
    /// <summary>A new key under <paramref name="prefix"/>: {prefix}{32 hex}.{jpg|png|webp}.</summary>
    public static string NewKey(string prefix, string contentType) =>
        $"{prefix}{Guid.NewGuid():N}.{SessionNoteAttachment.ExtensionFor(contentType)}";

    /// <returns>Null when the picture is fine, otherwise what is wrong with it.</returns>
    public static async Task<string?> CheckAsync(
        string prefix, string key, IObjectStorage storage, StorageOptions options, CancellationToken ct)
    {
        // Only keys this API hands out.
        var name = key.StartsWith(prefix, StringComparison.Ordinal) ? key[prefix.Length..] : null;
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
}
