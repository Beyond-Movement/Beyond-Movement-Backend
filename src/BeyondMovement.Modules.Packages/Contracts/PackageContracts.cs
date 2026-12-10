using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Packages.Contracts;

// Money crosses the wire as an integer count of piastres, never a decimal. See PackagePricing
// for why. Every price field in this file is named ...Minor to make that impossible to miss.

/// <param name="Features">
/// Ordered. The order sent is the order stored and the order returned; there is no separate
/// position field to keep in step.
/// <para>
/// Each entry is <c>{ text, code }</c>. <c>text</c> is the line the athlete reads and is always
/// free-form. <c>code</c> is <b>null or omitted for an ordinary feature</b> — the original
/// behaviour, and still the common case — or a <see cref="PackageFeatureCode"/> naming a feature
/// the backend acts on. At most one entry may carry a given non-null code; a repeat is
/// VALIDATION_FAILED.
/// </para>
/// </param>
public sealed record SavePackageOptionRequest(
    string Name,
    int Sessions,
    long DefaultPriceMinor,
    IReadOnlyList<PackageFeature> Features);

/// <param name="Version">
/// The version the caller last read. Editing, archiving or restoring with a stale version is
/// refused with CONCURRENCY_CONFLICT rather than silently overwriting the other device's change.
/// </param>
public sealed record EditPackageOptionRequest(
    string Name,
    int Sessions,
    long DefaultPriceMinor,
    IReadOnlyList<PackageFeature> Features,
    int Version);

/// <summary>Sent when archiving or restoring, which are also changes and also versioned.</summary>
public sealed record PackageOptionVersionRequest(int Version);

/// <summary>The Admin's view. Athletes never see this shape — they get a price, not a policy.</summary>
public sealed record PackageOptionResponse(
    Guid Id,
    string Name,
    int Sessions,
    long DefaultPriceMinor,
    string Currency,
    IReadOnlyList<PackageFeature> Features,
    bool IsArchived,
    DateTime? ArchivedAtUtc,
    int Version,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

/// <param name="PriceMinor">Piastres. Stored exactly as sent — never rounded.</param>
public sealed record SetCustomPriceRequest(long PriceMinor);

public sealed record CustomPriceResponse(
    Guid AthleteUserId,
    Guid PackageOptionId,
    long PriceMinor,
    string Currency);

/// <summary>
/// One card in the athlete's catalogue.
/// <para>
/// <see cref="PriceMinor"/> is the final price for this athlete, already accounting for a
/// custom override or loyalty. There is deliberately no field saying which applied, and no
/// default price to compare against: the athlete is shown a price, not the coach's pricing
/// policy, and a "was 4000" the athlete never agreed to would be an invention.
/// </para>
/// </summary>
public sealed record CatalogueItemResponse(
    Guid Id,
    string Name,
    int Sessions,
    IReadOnlyList<PackageFeature> Features,
    long PriceMinor,
    string Currency);

/// <summary>
/// One row of the Admin's pricing view for an athlete: the list price, what this athlete
/// actually pays, and which rule decided it.
/// <para>
/// The Admin counterpart of <see cref="CatalogueItemResponse"/>, and deliberately a different
/// shape rather than more fields on it. The athlete is shown a price; the coach is shown the
/// policy behind it, and a "was 4000" the athlete never agreed to must never reach them.
/// </para>
/// </summary>
/// <param name="DefaultPriceMinor">
/// The option's list price in piastres, before anything is applied. Equal to
/// <paramref name="EffectivePriceMinor"/> when <paramref name="PricingSource"/> is
/// <c>Default</c>.
/// </param>
/// <param name="EffectivePriceMinor">
/// What this athlete pays in piastres, and the number a purchase would be snapshotted at today.
/// Decided server-side by <c>PackagePricing.Resolve</c> — the client must not reproduce the rule.
/// </param>
/// <param name="PricingSource">
/// Which rule produced <paramref name="EffectivePriceMinor"/>: <c>Default</c>, <c>Loyalty</c>, or
/// <c>Custom</c>. <c>Custom</c> means an override exists for this athlete and this option, so
/// Remove Custom Price is the action that applies; the other two mean there is none to remove.
/// </param>
public sealed record AthletePricingItem(
    Guid PackageOptionId,
    string Name,
    int Sessions,
    long DefaultPriceMinor,
    long EffectivePriceMinor,
    PricingSource PricingSource);

/// <summary>
/// Everything the Athlete Pricing screen needs, in one call: the athlete's loyalty standing and
/// a priced row for every active package option.
/// </summary>
/// <param name="IsLoyal">
/// The same flag the athlete list and athlete detail carry, repeated here so the screen does not
/// need a second call to render the loyalty toggle beside the prices it affects.
/// </param>
/// <param name="LoyaltyDiscountPercent">
/// The discount this athlete's loyalty earns, or <b>null when they are not loyal</b> — there is
/// no percentage to state, and a number here would invite the screen to show "-15%" to someone
/// who does not get it.
/// <para>
/// It applies only to items whose <c>pricingSource</c> is <c>Loyalty</c>. A loyal athlete with an
/// override on one option pays the override on that row, undiscounted, and the loyalty price on
/// the others.
/// </para>
/// </summary>
/// <param name="Items">
/// Active options only — archived ones cannot be sold, so pricing them would be pricing something
/// nobody can buy. Ordered by name, matching the Admin's package-options list.
/// </param>
public sealed record AthletePricingResponse(
    Guid AthleteUserId,
    bool IsLoyal,
    int? LoyaltyDiscountPercent,
    string Currency,
    IReadOnlyList<AthletePricingItem> Items);

/// <summary>
/// Records that an athlete bought a catalogue option. Nothing about the price is in the request:
/// it is decided server-side from the option, the athlete's loyalty and any override, exactly as
/// the catalogue already shows it. An Admin who could send a price could send a different one
/// from the one the athlete was quoted.
/// </summary>
/// <param name="StartDate">Defaults to today, in UTC, when omitted.</param>
/// <param name="EndDate">Optional. A package normally ends when its sessions run out, not on a date.</param>
public sealed record PurchasePackageRequest(
    Guid PackageOptionId,
    DateOnly? StartDate = null,
    DateOnly? EndDate = null,
    string? Notes = null);

/// <summary>
/// A package an athlete owns.
/// <para>
/// <see cref="RemainingSessions"/> is sent even though it is <see cref="TotalSessions"/> minus
/// <see cref="UsedSessions"/>, so that the number the app displays and the number the server
/// deducts against are the same arithmetic, done once, here.
/// </para>
/// <para>
/// Note for the app: the UI shows <b>"New sessions pending"</b> rather than "0 sessions
/// remaining" (architecture C-04). That is a presentation rule — this field really is <c>0</c>
/// and must stay a number, or reports and deduction would each need a special case.
/// </para>
/// </summary>
/// <param name="IncludedFeatures">
/// The recognised features this package grants, frozen at purchase. <b>Often empty</b>, and empty
/// for every package bought before the codes existed.
/// <para>
/// This is what the app should read to <b>decide</b> — to show or hide a feature's action. In
/// particular, an athlete may ask to be observed only while their active package includes
/// <see cref="PackageFeatureCode.Observations"/>. It carries no display text on purpose: a rule
/// must never be decided by comparing words the coach is free to reword.
/// </para>
/// <para>
/// To <b>display</b> the card, read <paramref name="Features"/> instead. The two describe the
/// same package from the same moment and neither is derived from the other: this is the code set,
/// that is the lines as written.
/// </para>
/// <para>
/// Hiding the action is UX only. <c>POST /me/observation-requests</c> enforces the same rule and
/// answers 403 OBSERVATIONS_NOT_INCLUDED regardless of what the app drew.
/// </para>
/// </param>
/// <param name="Features">
/// The feature lines this package was sold with, <b>exactly as the athlete read them</b> and in
/// the order they read them — each one <c>{ text, code }</c>, with <c>code</c> null for an
/// ordinary line and a <see cref="PackageFeatureCode"/> for a recognised one.
/// <para>
/// <b>Snapshotted at purchase, never looked up.</b> It comes from the purchase that produced this
/// package, not from the catalogue entry it was bought from, so renaming, rewording or archiving
/// that entry afterwards cannot change what an existing package reports. That is the whole point
/// of it.
/// </para>
/// <para>
/// <b>Display only.</b> Never decide anything from <c>text</c> — the coach may word a line
/// however they like, in any language. Read <paramref name="IncludedFeatures"/>, or a line's own
/// <c>code</c>, for that.
/// </para>
/// <para>
/// <b>Often empty</b>, and empty for every package bought before the purchase record existed:
/// those were backfilled with an empty snapshot deliberately, because the catalogue may have been
/// edited since and copying it then would have fabricated a card nobody was shown. Render the
/// package without a feature list rather than treating it as an error.
/// </para>
/// </param>
public sealed record PurchasedPackageResponse(
    Guid Id,
    Guid AthleteProfileId,
    Guid? PackageOptionId,
    string Name,
    int TotalSessions,
    int UsedSessions,
    int RemainingSessions,
    IReadOnlyList<PackageFeatureCode> IncludedFeatures,
    IReadOnlyList<PackageFeature> Features,
    long PricePaidMinor,
    string Currency,
    DateOnly StartDate,
    DateOnly? EndDate,
    PurchasedPackageStatus Status,
    string? Notes,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    // Attended observations during this package that used none of its sessions, so the report
    // can read "4 sessions and 3 observations". Observations that deducted are in UsedSessions.
    int ObservationsAttended = 0);

public static class PurchasedPackageMapping
{
    /// <summary>
    /// <paramref name="features"/> is passed in rather than read from the package, for the reason
    /// <c>PackagePurchaseMapping.ToResponse</c> takes the athlete's name: the display lines live
    /// on the <c>PackagePurchase</c> in the Finance module, which this module may not reference.
    /// Every caller sits in the Api composition root, which is the only project that sees both.
    /// <para>
    /// It is a <b>required</b> parameter, deliberately, so that adding a call site cannot quietly
    /// produce a package whose card is empty. Pass <c>[]</c> only when the package genuinely has
    /// no snapshot.
    /// </para>
    /// </summary>
    public static PurchasedPackageResponse ToResponse(
        this PurchasedPackage x, IReadOnlyList<PackageFeature> features, int observationsAttended = 0) => new(
        x.Id, x.AthleteProfileId, x.PackageOptionId, x.Name, x.TotalSessions, x.UsedSessions,
        x.RemainingSessions, x.IncludedFeatures, features, x.PricePaidMinor, x.Currency,
        x.StartDate, x.EndDate, x.Status, x.Notes, x.CreatedAtUtc, x.UpdatedAtUtc, observationsAttended);
}
