using System.Collections.Concurrent;
using BeyondMovement.Infrastructure.Push;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Stands in for the Web Push services. Records what would have reached each device, and lets a
/// test say how a given device answers — delivered, gone, or unreachable.
/// <para>
/// Shared by every test in a fixture, so tests look only at their own devices' endpoints.
/// </para>
/// </summary>
public sealed class FakeWebPushSender : IWebPushSender
{
    private readonly ConcurrentQueue<(string Endpoint, PushPayload Payload)> _sent = new();
    private readonly ConcurrentDictionary<string, PushOutcome> _outcomes = new();

    public bool IsConfigured { get; set; } = true;

    public string? PublicKey => IsConfigured ? "BTestPublicKey" : null;

    /// <summary>Every push delivered to this endpoint, oldest first.</summary>
    public IReadOnlyList<PushPayload> SentTo(string endpoint) =>
        [.. _sent.Where(x => x.Endpoint == endpoint).Select(x => x.Payload)];

    /// <summary>How this device answers from now on. Unset devices accept.</summary>
    public void Answer(string endpoint, PushOutcome outcome) => _outcomes[endpoint] = outcome;

    public Task<PushOutcome> SendAsync(PushTarget target, PushPayload payload, CancellationToken ct)
    {
        var outcome = _outcomes.GetValueOrDefault(target.Endpoint, PushOutcome.Delivered);
        if (outcome == PushOutcome.Delivered) _sent.Enqueue((target.Endpoint, payload));
        return Task.FromResult(outcome);
    }

    /// <summary>A plausible, unique browser endpoint.</summary>
    public static string NewEndpoint() => $"https://push.test/send/{Guid.NewGuid():N}";
}
