using System.Net;
using System.Security.Cryptography;
using BeyondMovement.Infrastructure.Push;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BeyondMovement.UnitTests.Notifications;

/// <summary>
/// The real sender against a stubbed push service: proves the generated VAPID keys are in the
/// format the library signs with, that the payload is encrypted for a real browser key, and that
/// each push-service answer maps to the right outcome.
/// </summary>
public class WebPushSenderTests
{
    private sealed class StubPushService(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public byte[]? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(status);
        }
    }

    private static (VapidWebPushSender Sender, StubPushService Service) Create(HttpStatusCode status, bool configured = true)
    {
        var (publicKey, privateKey) = VapidKeyGenerator.Generate();
        var options = new PushOptions
        {
            Vapid = configured
                ? new VapidOptions { PublicKey = publicKey, PrivateKey = privateKey, Subject = "mailto:ops@example.com" }
                : new VapidOptions()
        };
        var service = new StubPushService(status);
        return (new VapidWebPushSender(new HttpClient(service), Options.Create(options),
            NullLogger<VapidWebPushSender>.Instance), service);
    }

    /// <summary>A browser's subscription keys: its own P-256 public key and a 16-byte auth secret.</summary>
    private static PushTarget Browser()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);
        byte[] point = [0x04, .. p.Q.X!, .. p.Q.Y!];
        return new PushTarget("https://push.example.com/send/abc", B64(point), B64(RandomNumberGenerator.GetBytes(16)));
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static readonly PushPayload Payload =
        new("Session booked", "Your online session is booked.", "/athlete/sessions/1", Guid.NewGuid(), "SessionBooked:1");

    [Fact]
    public void Generated_keys_are_a_P256_pair_in_base64url()
    {
        var (publicKey, privateKey) = VapidKeyGenerator.Generate();

        Assert.DoesNotContain('=', publicKey);
        Assert.Equal(65, Convert.FromBase64String(Pad(publicKey)).Length);
        Assert.Equal(0x04, Convert.FromBase64String(Pad(publicKey))[0]);
        Assert.Equal(32, Convert.FromBase64String(Pad(privateKey)).Length);
    }

    [Fact]
    public async Task A_push_is_signed_with_vapid_and_encrypted_for_the_browser()
    {
        var (sender, service) = Create(HttpStatusCode.Created);

        var outcome = await sender.SendAsync(Browser(), Payload, CancellationToken.None);

        Assert.Equal(PushOutcome.Delivered, outcome);
        Assert.Equal("https://push.example.com/send/abc", service.Request!.RequestUri!.ToString());

        // VAPID: the server proves who it is; Apple refuses pushes without this.
        var authorization = service.Request.Headers.Authorization!;
        Assert.Equal("vapid", authorization.Scheme);
        Assert.Contains("k=", authorization.Parameter);

        // RFC 8291 aes128gcm: the body is ciphertext, never the JSON in the clear.
        Assert.Equal("aes128gcm", service.Request.Content!.Headers.ContentEncoding.Single());
        Assert.DoesNotContain("Session booked", System.Text.Encoding.UTF8.GetString(service.Body!));
        Assert.True(service.Request.Headers.Contains("TTL"));
        Assert.Equal("high", service.Request.Headers.GetValues("Urgency").Single());

        // A topic collapses a queued push with the next one of the same tag; at most 32 characters.
        var topic = service.Request.Headers.GetValues("Topic").Single();
        Assert.InRange(topic.Length, 1, 32);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, PushOutcome.SubscriptionExpired)]
    [InlineData(HttpStatusCode.NotFound, PushOutcome.SubscriptionExpired)]
    [InlineData(HttpStatusCode.TooManyRequests, PushOutcome.TransientFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, PushOutcome.TransientFailure)]
    [InlineData(HttpStatusCode.BadRequest, PushOutcome.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, PushOutcome.Rejected)]
    public async Task Each_push_service_answer_maps_to_an_outcome(HttpStatusCode status, PushOutcome expected)
    {
        var (sender, _) = Create(status);

        Assert.Equal(expected, await sender.SendAsync(Browser(), Payload, CancellationToken.None));
    }

    [Fact]
    public async Task Unparseable_browser_keys_are_rejected_not_retried()
    {
        var (sender, _) = Create(HttpStatusCode.Created);

        var outcome = await sender.SendAsync(new PushTarget("https://push.example.com/x", "not-a-key", "nope"),
            Payload, CancellationToken.None);

        Assert.Equal(PushOutcome.Rejected, outcome);
    }

    [Fact]
    public async Task Without_keys_nothing_is_sent_and_no_public_key_is_offered()
    {
        var (sender, service) = Create(HttpStatusCode.Created, configured: false);

        Assert.False(sender.IsConfigured);
        Assert.Null(sender.PublicKey);
        Assert.Equal(PushOutcome.Rejected, await sender.SendAsync(Browser(), Payload, CancellationToken.None));
        Assert.Null(service.Request);
    }

    private static string Pad(string b64url)
    {
        var s = b64url.Replace('-', '+').Replace('_', '/');
        return s + new string('=', (4 - s.Length % 4) % 4);
    }
}
