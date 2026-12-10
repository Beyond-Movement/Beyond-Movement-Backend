using BeyondMovement.Modules.Scheduling.Domain;

namespace BeyondMovement.Modules.Scheduling.Calendly;

/// <summary>
/// What Calendly's location kinds mean for a booking. Calendly spells them two ways: an event
/// type's <c>locations[].kind</c> and a booking request use <c>zoom_conference</c> and
/// <c>gotomeeting_conference</c>, while a scheduled event's <c>location.type</c> says
/// <c>zoom</c> and <c>gotomeeting</c>. Both are accepted everywhere here.
/// </summary>
public static class CalendlyLocations
{
    public const string Physical = "physical";

    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
    {
        "google_conference", "zoom_conference", "zoom", "microsoft_teams_conference",
        "webex_conference", "gotomeeting_conference", "gotomeeting"
    };

    /// <summary>Kinds whose booking request carries a <c>location</c> string; the rest send only the kind.</summary>
    private static readonly HashSet<string> TakesValue = new(StringComparer.OrdinalIgnoreCase)
    {
        Physical, "outbound_call", "ask_invitee", "custom"
    };

    /// <summary>
    /// The session's delivery type from where it actually happens. One Calendly link can offer
    /// both an address and a video call, so the link alone cannot say which the athlete chose;
    /// a kind that says neither keeps the link's configured type.
    /// </summary>
    public static DeliveryType DeliveryFor(string? kind, DeliveryType configured) =>
        string.Equals(kind, Physical, StringComparison.OrdinalIgnoreCase) ? DeliveryType.FaceToFace
        : kind is not null && Video.Contains(kind) ? DeliveryType.Online
        : configured;

    public static bool AcceptsValue(string kind) => TakesValue.Contains(kind);

    /// <summary>
    /// Whether the athlete must supply the location text: something only they know (their own
    /// address or phone number), or an address/custom place the host left blank. A video call or
    /// an inbound call never needs one - Calendly creates the link or the number itself.
    /// </summary>
    public static bool NeedsValue(CalendlyLocationOption option) =>
        option.Kind.ToLowerInvariant() switch
        {
            "ask_invitee" or "outbound_call" => true,
            Physical or "custom" => string.IsNullOrWhiteSpace(option.Location),
            _ => false
        };
}
