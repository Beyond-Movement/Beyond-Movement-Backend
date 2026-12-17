using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Finance;

/// <summary>
/// The authoritative error codes for package purchases and payment, published in the OpenAPI
/// document by <c>SchemaNormalizingTransformer</c>.
/// <para>
/// Codes the catalogue and purchase model already own are deliberately reused rather than
/// duplicated with a Finance-flavoured name: selecting an option that does not exist is still
/// <c>PACKAGE_OPTION_NOT_FOUND</c>, selecting an archived one is still
/// <c>PACKAGE_OPTION_ARCHIVED</c>, and an athlete who already has a package still gets
/// <c>ACTIVE_PACKAGE_EXISTS</c>. Two names for one condition is how clients end up handling
/// only one of them.
/// </para>
/// </summary>
public static class FinanceErrorCodes
{
    public const string PurchaseNotFound = "PURCHASE_NOT_FOUND";
    public const string InstaPayNotConfigured = "INSTAPAY_NOT_CONFIGURED";
    public const string ExpenseNotFound = "EXPENSE_NOT_FOUND";

    /// <summary>
    /// 409 from <c>cancel</c> and <c>remind</c> on a purchase that is already paid: a paid
    /// purchase is the record of money that arrived and cannot be withdrawn.
    /// <para>
    /// It was unpublished until cancelling existed, when no request could produce it; it is also
    /// still a guard in <c>MarkPaid</c> and <c>ReviseSelection</c>, so a later change which drops
    /// an outer check cannot silently overwrite who paid and when.
    /// </para>
    /// </summary>
    public const string PurchaseAlreadyPaid = "PURCHASE_ALREADY_PAID";

    /// <summary>
    /// The coach cancelled this request, so it can no longer be paid or reminded about. Returned
    /// by <c>mark-paid</c> and <c>remind</c> on a cancelled purchase.
    /// </summary>
    public const string PurchaseCancelled = "PURCHASE_CANCELLED";

    public static readonly string[] All =
    [
        PurchaseNotFound, InstaPayNotConfigured, ExpenseNotFound, PurchaseAlreadyPaid, PurchaseCancelled
    ];
}

public static class FinanceErrors
{
    /// <summary>
    /// Also returned for a purchase belonging to another coach, and for an athlete asking for a
    /// purchase that is not theirs — the API never confirms that an id it will not serve exists.
    /// </summary>
    public static readonly Error PurchaseNotFound = new(
        FinanceErrorCodes.PurchaseNotFound, "No such purchase.", 404);

    /// <summary>See <see cref="FinanceErrorCodes.PurchaseAlreadyPaid"/>.</summary>
    public static readonly Error PurchaseAlreadyPaid = new(
        FinanceErrorCodes.PurchaseAlreadyPaid,
        "This purchase has already been paid and can no longer be changed.", 409);

    /// <summary>The coach cancelled this request; it can no longer be paid.</summary>
    public static readonly Error PurchaseCancelled = new(
        FinanceErrorCodes.PurchaseCancelled,
        "This package request was cancelled and can no longer be paid.", 409);

    /// <summary>
    /// Also returned for an expense belonging to another coach. An expense is the coach's
    /// own record of what they spent, so somebody else's is indistinguishable from one that
    /// does not exist - the same rule every other resource in this API follows.
    /// </summary>
    public static readonly Error ExpenseNotFound = new(
        FinanceErrorCodes.ExpenseNotFound, "No such expense.", 404);

    /// <summary>
    /// 503 rather than 404: the endpoint exists and will work once the coach's InstaPay details
    /// are configured. A 404 would tell the app the feature is absent, and it would reasonably
    /// hide the Pay button for good.
    /// </summary>
    public static readonly Error InstaPayNotConfigured = new(
        FinanceErrorCodes.InstaPayNotConfigured,
        "Payment instructions have not been configured yet.", 503);
}
