using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Scheduling.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BeyondMovement.Modules.Scheduling.Calendly;

/// <summary>One Calendly link as this API treats it: its session type, and whether the Book screen offers it.</summary>
/// <param name="Saved">True when the coach set it on her Booking links screen; false when it comes from configuration.</param>
public sealed record BookingLinkSetting(string Uri, DeliveryType DeliveryType, bool ShowInApp, bool Saved);

/// <summary>
/// Which Calendly links this API knows, and how. Two sources: the coach's choices from her
/// Booking links screen (the BookingLinks table), and the server's configured list
/// (Calendly:EventTypes), which is what every link used before that screen existed. Her choice
/// wins for a link she has set; a configured link she has not touched is shown, as it always was.
/// Scoped: read once per request.
/// </summary>
public sealed class BookingLinkCatalogue
{
    private readonly ISchedulingDbContext? _db;
    private readonly CalendlyOptions _options;
    private IReadOnlyList<BookingLinkSetting>? _all;

    public BookingLinkCatalogue(ISchedulingDbContext db, IOptions<CalendlyOptions> options)
    {
        _db = db;
        _options = options.Value;
    }

    private BookingLinkCatalogue(CalendlyOptions options, IReadOnlyList<BookingLink> saved)
    {
        _options = options;
        _all = Merge(options, saved);
    }

    /// <summary>A catalogue over a fixed set of saved choices, without a database: for unit tests.</summary>
    public static BookingLinkCatalogue Preloaded(CalendlyOptions options, params BookingLink[] saved) => new(options, saved);

    public bool Configured => _options.Configured;

    public async Task<IReadOnlyList<BookingLinkSetting>> AllAsync(CancellationToken ct) =>
        _all ??= Merge(_options, await _db!.BookingLinks.AsNoTracking().ToListAsync(ct));

    /// <summary>
    /// Any known link, shown or hidden: a booking made through a link the coach has since hidden
    /// is still hers and must keep syncing.
    /// </summary>
    public async Task<BookingLinkSetting?> FindByUriAsync(string uri, CancellationToken ct) =>
        (await AllAsync(ct)).FirstOrDefault(x => SameUri(x.Uri, uri));

    /// <summary>A link athletes may book now, by its trailing identifier; null for a hidden or unknown one.</summary>
    public async Task<BookingLinkSetting?> FindBookableByIdAsync(string id, CancellationToken ct) =>
        (await AllAsync(ct)).FirstOrDefault(x => x.ShowInApp &&
            string.Equals(IdOf(x.Uri), id, StringComparison.OrdinalIgnoreCase));

    public static string IdOf(string uri) => uri.TrimEnd('/').Split('/').Last();

    public static bool SameUri(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<BookingLinkSetting> Merge(CalendlyOptions options, IReadOnlyList<BookingLink> saved)
    {
        var result = saved.Select(x => new BookingLinkSetting(x.EventTypeUri, x.DeliveryType, x.ShowInApp, Saved: true)).ToList();
        foreach (var configured in options.EventTypes)
            if (!result.Any(x => SameUri(x.Uri, configured.Uri)))
                result.Add(new BookingLinkSetting(configured.Uri, configured.DeliveryType, ShowInApp: true, Saved: false));
        return result;
    }
}
