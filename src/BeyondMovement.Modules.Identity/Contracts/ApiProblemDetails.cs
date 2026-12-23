using System.Text.Json.Serialization;

namespace BeyondMovement.Modules.Identity.Contracts;

/// <summary>
/// RFC 7807 Problem Details plus the two fields CLAUDE.md section 7 requires on every error.
/// <para>
/// This is a declared type rather than the framework's built-in ProblemDetails so that
/// <c>errorCode</c> and <c>correlationId</c> appear in the generated contract. The mobile app
/// switches on <see cref="ErrorCode"/>; it must never branch on <see cref="Title"/>, which is
/// human-readable text that may change without notice.
/// </para>
/// </summary>
public sealed record ApiProblemDetails
{
    /// <summary>A URI identifying the problem type.</summary>
    public string? Type { get; init; }

    /// <summary>Human-readable summary. For display only — never branch on this.</summary>
    public string? Title { get; init; }

    /// <summary>The HTTP status code, repeated in the body.</summary>
    public int Status { get; init; }

    /// <summary>Optional longer explanation.</summary>
    public string? Detail { get; init; }

    /// <summary>The stable machine-readable code. This is what clients switch on.</summary>
    public required string ErrorCode { get; init; }

    /// <summary>Identifies this exact request in the server logs. Include it in bug reports.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>
    /// Seconds until the caller may retry, when knowable. Present on <c>ACCOUNT_LOCKED</c>;
    /// mirrored in the <c>Retry-After</c> header.
    /// </summary>
    public int? RetryAfterSeconds { get; init; }

    /// <summary>
    /// Per-field validation messages, keyed by property name. Present only on
    /// <c>VALIDATION_FAILED</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string[]>? Errors { get; init; }
}

/// <summary>
/// Every <c>errorCode</c> this API can return. Kept here so the value set is visible in the
/// generated contract instead of living only in prose.
/// </summary>
public static class ApiErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string AccountLocked = "ACCOUNT_LOCKED";
    public const string AccountPaused = "ACCOUNT_PAUSED";

    /// <summary>
    /// A paused athlete tried to book, move a session, or ask for an observation. They are
    /// still signed in; only these are closed until the coach reactivates them.
    /// </summary>
    public const string BookingPaused = "BOOKING_PAUSED";
    public const string InvalidToken = "INVALID_TOKEN";
    public const string InvalidRefreshToken = "INVALID_REFRESH_TOKEN";

    /// <summary>
    /// The refresh token was spent moments ago by another request carrying the same token - a
    /// duplicate or a concurrent refresh, not a replay. Nothing was issued and nothing revoked.
    /// </summary>
    public const string RefreshSuperseded = "REFRESH_SUPERSEDED";

    /// <summary><c>X-Token-Transport</c> was sent with a value other than <c>cookie</c>.</summary>
    public const string TokenTransportUnsupported = "TOKEN_TRANSPORT_UNSUPPORTED";

    /// <summary>Cookie transport was requested from a missing or untrusted <c>Origin</c>.</summary>
    public const string OriginNotAllowed = "ORIGIN_NOT_ALLOWED";
    public const string InvalidResetToken = "INVALID_RESET_TOKEN";
    public const string InvalidGoogleToken = "INVALID_GOOGLE_TOKEN";
    public const string InvitationRequired = "INVITATION_REQUIRED";
    public const string PasswordNotSet = "PASSWORD_NOT_SET";

    public const string InvitationInvalid = "INVITATION_INVALID";
    public const string InvitationExpired = "INVITATION_EXPIRED";
    public const string InvitationUsed = "INVITATION_USED";
    public const string InvitationRevoked = "INVITATION_REVOKED";

    /// <summary>The invitation was saved but its email could not be sent; sending again is safe.</summary>
    public const string InvitationEmailFailed = "INVITATION_EMAIL_FAILED";
    public const string RegistrationTokenInvalid = "REGISTRATION_TOKEN_INVALID";
    public const string GoogleEmailMismatch = "GOOGLE_EMAIL_MISMATCH";
    public const string EmailAlreadyRegistered = "EMAIL_ALREADY_REGISTERED";
    public const string ProfileAlreadyCompleted = "PROFILE_ALREADY_COMPLETED";
    public const string TooManyRequests = "TOO_MANY_REQUESTS";
    public const string AthleteNotFound = "ATHLETE_NOT_FOUND";

    /// <summary>
    /// Deliberately the same string the Scheduling module uses for a bad booking zone. One
    /// meaning, one code — the app should not need two cases for "that is not a time zone".
    /// </summary>
    public const string TimeZoneInvalid = "TIME_ZONE_INVALID";

    /// <summary>A quote that does not exist, or belongs to another coach.</summary>
    public const string QuoteNotFound = "QUOTE_NOT_FOUND";

    /// <summary>An announcement that does not exist, or belongs to another coach.</summary>
    public const string AnnouncementNotFound = "ANNOUNCEMENT_NOT_FOUND";

    /// <summary>The email provider would not take the monthly report.</summary>
    public const string ReportEmailFailed = "REPORT_EMAIL_FAILED";

    /// <summary>A parent account calling something only an athlete or the coach may.</summary>
    public const string ParentNotAllowed = "PARENT_NOT_ALLOWED";

    /// <summary>A parent acting for a child without saying which child (the X-Athlete-Id header).</summary>
    public const string AthleteRequired = "ATHLETE_REQUIRED";

    /// <summary>The parent link does not exist, or belongs to another coach's athlete.</summary>
    public const string ParentNotFound = "PARENT_NOT_FOUND";

    /// <summary>The email already has an account that is not a parent's, so it cannot become one.</summary>
    public const string EmailNotAParent = "EMAIL_NOT_A_PARENT";

    /// <summary>A follow-up request that does not exist, or belongs to another coach or child.</summary>
    public const string FollowUpRequestNotFound = "FOLLOW_UP_REQUEST_NOT_FOUND";

    /// <summary>A follow-up request has already been answered or cancelled.</summary>
    public const string FollowUpRequestNotPending = "FOLLOW_UP_REQUEST_NOT_PENDING";

    /// <summary>A follow-up call is asked for the same day, or for a day in the past.</summary>
    public const string FollowUpTooSoon = "FOLLOW_UP_TOO_SOON";

    /// <summary>The child already has a pending or accepted follow-up call that month.</summary>
    public const string FollowUpMonthTaken = "FOLLOW_UP_MONTH_TAKEN";

    /// <summary>Only a parent can ask for a follow-up call.</summary>
    public const string ParentOnly = "PARENT_ONLY";

    /// <summary>A shop item that does not exist, or belongs to another coach.</summary>
    public const string ShopItemNotFound = "SHOP_ITEM_NOT_FOUND";

    /// <summary>The shop item's image was not uploaded, or is not the image that was declared.</summary>
    public const string ShopImageInvalid = "SHOP_IMAGE_INVALID";

    /// <summary>Points are being tried by a few athletes first, and this athlete is not one of them yet.</summary>
    public const string PointsNotAvailable = "POINTS_NOT_AVAILABLE";

    /// <summary>The letter feature is being tried by a few athletes first, and this athlete is not one of them.</summary>
    public const string LetterNotAvailable = "LETTER_NOT_AVAILABLE";

    /// <summary>The athlete has not started a letter, or (for the coach) this athlete has none.</summary>
    public const string LetterNotFound = "LETTER_NOT_FOUND";

    /// <summary>The letter is sealed, so it can no longer be changed.</summary>
    public const string LetterSealed = "LETTER_SEALED";

    /// <summary>The time for writing and sealing this year's letter has passed.</summary>
    public const string LetterWindowClosed = "LETTER_WINDOW_CLOSED";

    /// <summary>A letter with no text and no photo cannot be sealed.</summary>
    public const string LetterEmpty = "LETTER_EMPTY";

    /// <summary>A letter photo was not uploaded here, or is not a valid image.</summary>
    public const string LetterPhotoInvalid = "LETTER_PHOTO_INVALID";

    public static readonly string[] All =
    [
        ValidationFailed, InvalidCredentials, AccountLocked, AccountPaused, BookingPaused, InvalidToken,
        InvalidRefreshToken, RefreshSuperseded, TokenTransportUnsupported, OriginNotAllowed, InvalidResetToken, InvalidGoogleToken, InvitationRequired, PasswordNotSet,
        InvitationInvalid, InvitationExpired, InvitationUsed, InvitationRevoked, InvitationEmailFailed,
        RegistrationTokenInvalid, GoogleEmailMismatch, EmailAlreadyRegistered,
        ProfileAlreadyCompleted, TooManyRequests, AthleteNotFound, TimeZoneInvalid, QuoteNotFound, ReportEmailFailed,
        AnnouncementNotFound, ParentNotAllowed, AthleteRequired, ParentNotFound, EmailNotAParent,
        FollowUpRequestNotFound, FollowUpRequestNotPending, FollowUpTooSoon, FollowUpMonthTaken, ParentOnly,
        ShopItemNotFound, ShopImageInvalid, PointsNotAvailable,
        LetterNotAvailable, LetterNotFound, LetterSealed, LetterWindowClosed, LetterEmpty, LetterPhotoInvalid
    ];
}
