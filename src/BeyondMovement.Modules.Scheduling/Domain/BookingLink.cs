namespace BeyondMovement.Modules.Scheduling.Domain;

/// <summary>
/// The coach's own choice for one of her Calendly links (event types): whether athletes can book
/// it in the app, and whether it is an online or a face-to-face session. Set from her Booking
/// links screen. A link with no row here falls back to the server's configured list, which is
/// how the links that existed before this screen keep working unchanged.
/// </summary>
public sealed class BookingLink
{
    public Guid Id { get; private set; } = Guid.NewGuid();

    /// <summary>The Calendly event type's URI, exactly as Calendly returns it.</summary>
    public string EventTypeUri { get; private set; } = null!;
    public DeliveryType DeliveryType { get; private set; }

    /// <summary>
    /// Whether athletes and parents see it on the Book screen. A hidden link still syncs: a
    /// session already booked through it stays in step with Calendly and can still be moved.
    /// </summary>
    public bool ShowInApp { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private BookingLink() { }

    public static BookingLink Create(string eventTypeUri, DeliveryType deliveryType, bool showInApp, DateTime nowUtc) =>
        new() { EventTypeUri = eventTypeUri, DeliveryType = deliveryType, ShowInApp = showInApp, UpdatedAtUtc = nowUtc };

    public void Update(DeliveryType deliveryType, bool showInApp, DateTime nowUtc)
    {
        DeliveryType = deliveryType;
        ShowInApp = showInApp;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>The two kinds a Calendly link can be. Observations and follow-up calls never come from one.</summary>
    public static bool IsBookableType(DeliveryType type) => type is DeliveryType.Online or DeliveryType.FaceToFace;
}
