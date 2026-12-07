using System.Net;
using System.Security.Cryptography;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Infrastructure.Push;

/// <summary>
/// Web Push (RFC 8030) with VAPID (RFC 8292). Works for the installed PWA on iPhone (iOS 16.4+),
/// Android and desktop browsers — no Firebase project, no app-store build.
/// <para>
/// Configured by <c>Push__Vapid__PublicKey</c>, <c>Push__Vapid__PrivateKey</c> and
/// <c>Push__Vapid__Subject</c>. Generate a pair with <c>dotnet run -- vapid-keys</c>. The private
/// key is a secret. Without a pair the API runs normally, notifications still appear in the app,
/// and only push is skipped.
/// </para>
/// </summary>
public sealed class PushOptions
{
    public const string SectionName = "Push";

    public VapidOptions Vapid { get; set; } = new();

    /// <summary>How long a push service keeps trying to reach an offline device. A day by default.</summary>
    public int TimeToLiveSeconds { get; set; } = 24 * 60 * 60;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Vapid.PublicKey) && !string.IsNullOrWhiteSpace(Vapid.PrivateKey)
        && !string.IsNullOrWhiteSpace(Vapid.Subject);
}

public sealed class VapidOptions
{
    /// <summary>Base64url, the 65-byte uncompressed P-256 point. Public — the browser needs it.</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Base64url, the 32-byte P-256 private scalar. A secret.</summary>
    public string PrivateKey { get; set; } = "";

    /// <summary>
    /// A <c>mailto:</c> or <c>https:</c> contact the push services can reach if this server
    /// misbehaves. Apple refuses pushes without one.
    /// </summary>
    public string Subject { get; set; } = "";
}

/// <summary>What to show on the device.</summary>
/// <param name="Tag">Notifications with the same tag replace each other on the device.</param>
public sealed record PushPayload(string Title, string Body, string Link, Guid NotificationId, string Tag);

/// <summary>One device's subscription, as stored.</summary>
public sealed record PushTarget(string Endpoint, string P256dh, string Auth);

public enum PushOutcome
{
    Delivered,

    /// <summary>The push service says this subscription is gone (404/410). Delete it.</summary>
    SubscriptionExpired,

    /// <summary>The request was refused for good (bad payload, bad key). Do not retry.</summary>
    Rejected,

    /// <summary>Worth trying again later: a network error, a 429, a 5xx.</summary>
    TransientFailure
}

public interface IWebPushSender
{
    bool IsConfigured { get; }
    string? PublicKey { get; }
    Task<PushOutcome> SendAsync(PushTarget target, PushPayload payload, CancellationToken ct);
}

public sealed class VapidWebPushSender(
    HttpClient http, IOptions<PushOptions> options, ILogger<VapidWebPushSender> logger) : IWebPushSender
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    private PushOptions Options => options.Value;

    public bool IsConfigured => Options.IsConfigured;

    public string? PublicKey => IsConfigured ? Options.Vapid.PublicKey : null;

    public async Task<PushOutcome> SendAsync(PushTarget target, PushPayload payload, CancellationToken ct)
    {
        if (!IsConfigured) return PushOutcome.Rejected;

        var client = new PushServiceClient(http)
        {
            DefaultAuthentication = new VapidAuthentication(Options.Vapid.PublicKey, Options.Vapid.PrivateKey)
            {
                Subject = Options.Vapid.Subject
            },
            // The delivery job owns retrying; the library must not sleep inside a request.
            AutoRetryAfter = false
        };

        var subscription = new PushSubscription { Endpoint = target.Endpoint };
        subscription.SetKey(PushEncryptionKeyName.P256DH, target.P256dh);
        subscription.SetKey(PushEncryptionKeyName.Auth, target.Auth);

        var message = new PushMessage(System.Text.Json.JsonSerializer.Serialize(payload, Json))
        {
            // A topic replaces an undelivered push with the same topic while the device is
            // offline, so a phone that was off for an hour gets one chat alert, not twenty.
            // Topics are at most 32 URL-safe characters.
            Topic = TopicFor(payload.Tag),
            TimeToLive = Options.TimeToLiveSeconds,
            Urgency = PushMessageUrgency.High
        };

        try
        {
            await client.RequestPushMessageDeliveryAsync(subscription, message, ct);
            return PushOutcome.Delivered;
        }
        catch (PushServiceClientException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return PushOutcome.SubscriptionExpired;
        }
        catch (PushServiceClientException ex) when ((int)ex.StatusCode is 429 or >= 500)
        {
            logger.LogWarning("Push service answered {Status}; will retry", (int)ex.StatusCode);
            return PushOutcome.TransientFailure;
        }
        catch (PushServiceClientException ex)
        {
            // 400 (malformed), 403 (VAPID key does not match the subscription), 413 (too large).
            logger.LogWarning("Push service refused a message with {Status}: {Body}", (int)ex.StatusCode, ex.Body);
            return PushOutcome.Rejected;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the push service; will retry");
            return PushOutcome.TransientFailure;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or CryptographicException)
        {
            // A stored key the library cannot parse. Retrying cannot fix it.
            logger.LogWarning(ex, "Push subscription keys could not be used");
            return PushOutcome.Rejected;
        }
    }

    private static string TopicFor(string tag)
    {
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tag));
        return Convert.ToBase64String(hash, 0, 24).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..32];
    }
}

/// <summary>Creates a VAPID key pair. Used by the <c>vapid-keys</c> operator command.</summary>
public static class VapidKeyGenerator
{
    public static (string PublicKey, string PrivateKey) Generate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(includePrivateParameters: true);

        var publicKey = new byte[65];
        publicKey[0] = 0x04;
        p.Q.X!.CopyTo(publicKey, 1);
        p.Q.Y!.CopyTo(publicKey, 33);

        return (Base64Url(publicKey), Base64Url(p.D!));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
