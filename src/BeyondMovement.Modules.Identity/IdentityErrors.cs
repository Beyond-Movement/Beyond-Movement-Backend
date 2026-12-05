using BeyondMovement.Modules.Identity.Contracts;
using BeyondMovement.SharedKernel;

namespace BeyondMovement.Modules.Identity;

/// <summary>
/// Stable error codes for this module. The mobile app switches on these strings —
/// renaming one is a contract change (CLAUDE.md section 7).
/// </summary>
public static class IdentityErrors
{
    /// <summary>
    /// Deliberately identical for "no such user" and "wrong password". Different messages
    /// would let an attacker enumerate accounts.
    /// </summary>
    public static readonly Error InvalidCredentials =
        new(ApiErrorCodes.InvalidCredentials, "Email or password is incorrect.", Status.Unauthorized);

    public static readonly Error AccountLocked =
        new(ApiErrorCodes.AccountLocked, "Too many failed attempts. Try again later.", Status.Locked);

    public static readonly Error AccountPaused =
        new(ApiErrorCodes.AccountPaused, "This account is paused.", Status.Forbidden);

    public static readonly Error InvalidRefreshToken =
        new(ApiErrorCodes.InvalidRefreshToken, "The refresh token is invalid or expired.", Status.Unauthorized);

    public static readonly Error TokenTransportUnsupported =
        new(ApiErrorCodes.TokenTransportUnsupported,
            "X-Token-Transport must be 'cookie', or be left out.", Status.BadRequest);

    public static readonly Error OriginNotAllowed =
        new(ApiErrorCodes.OriginNotAllowed,
            "Cookie transport is only available to the Beyond Movement web app.", Status.Forbidden);

    public static readonly Error RefreshSuperseded =
        new(ApiErrorCodes.RefreshSuperseded,
            "This refresh token was already used by another request moments ago.", Status.Unauthorized);

    public static readonly Error InvalidResetToken =
        new(ApiErrorCodes.InvalidResetToken, "The reset link is invalid or has expired.", Status.BadRequest);

    public static readonly Error InvalidGoogleToken =
        new(ApiErrorCodes.InvalidGoogleToken, "The Google sign-in could not be verified.", Status.Unauthorized);

    /// <summary>
    /// BR-01. Google sign-in authenticates; it never registers. A Google account with no
    /// matching user is turned away rather than onboarded.
    /// </summary>
    public static readonly Error InvitationRequired =
        new(ApiErrorCodes.InvitationRequired,
            "This platform is invitation-only. Ask your coach for an invitation.", Status.Forbidden);

    /// <summary>
    /// A Google-only account has no password to change. Such users set their first password
    /// through Forgot Password instead.
    /// </summary>
    public static readonly Error PasswordNotSet =
        new(ApiErrorCodes.PasswordNotSet,
            "This account has no password yet. Use Forgot Password to set one.", Status.BadRequest);

    // --- invitations ------------------------------------------------------
    // Four distinct codes rather than one: the Invitation Error screen shows a different
    // message and a different next action for each (UI/UX section on Enter Invitation Code).

    public static readonly Error InvitationInvalid =
        new(ApiErrorCodes.InvitationInvalid, "That invitation code is not valid.", Status.BadRequest);

    public static readonly Error InvitationExpired =
        new(ApiErrorCodes.InvitationExpired, "That invitation has expired. Ask your coach to send a new one.", Status.BadRequest);

    public static readonly Error InvitationUsed =
        new(ApiErrorCodes.InvitationUsed, "That invitation has already been used.", Status.BadRequest);

    public static readonly Error InvitationRevoked =
        new(ApiErrorCodes.InvitationRevoked, "That invitation was cancelled by your coach.", Status.BadRequest);

    /// <summary>
    /// The invitation is saved but its email did not go out. Sending to the same address again
    /// replaces the code, so retrying is safe and is the whole recovery.
    /// </summary>
    public static readonly Error InvitationEmailFailed =
        new(ApiErrorCodes.InvitationEmailFailed,
            "The invitation was saved, but the email could not be sent. Try sending it again in a few minutes.",
            Status.BadGateway);

    public static readonly Error RegistrationTokenInvalid =
        new(ApiErrorCodes.RegistrationTokenInvalid,
            "This registration session has expired. Enter your invitation code again.", Status.BadRequest);

    /// <summary>
    /// Enforces "each invitation can be used only for its intended athlete": a Google account
    /// with a different address cannot redeem someone else's invitation.
    /// </summary>
    public static readonly Error GoogleEmailMismatch =
        new(ApiErrorCodes.GoogleEmailMismatch,
            "Your Google account's email does not match the invited address.", Status.BadRequest);

    public static readonly Error EmailAlreadyRegistered =
        new(ApiErrorCodes.EmailAlreadyRegistered, "An account already exists for this address.", Status.Conflict);

    public static readonly Error ProfileAlreadyCompleted =
        new(ApiErrorCodes.ProfileAlreadyCompleted, "This profile has already been completed.", Status.Conflict);

    /// <summary>
    /// Unknown athlete, another coach's athlete, or a deleted one — deliberately the same
    /// answer for all three. A 403 would confirm the record exists (CLAUDE.md section 6).
    /// </summary>
    public static readonly Error AthleteNotFound =
        new(ApiErrorCodes.AthleteNotFound, "No such athlete.", Status.NotFound);

    /// <summary>
    /// The submitted zone is not one this server can resolve.
    /// <para>
    /// Refused rather than quietly ignored: the dashboard's own resolver falls back to UTC
    /// without complaint, so a rejected write is the only place a bad id is ever visible.
    /// </para>
    /// </summary>
    public static readonly Error TimeZoneInvalid =
        new(ApiErrorCodes.TimeZoneInvalid, "Use a valid IANA time zone, such as Africa/Cairo.", Status.BadRequest);

    /// <summary>Lockout with the remaining time, so the app can show a real countdown.</summary>
    public static Error LockedFor(TimeSpan remaining) =>
        AccountLocked with { RetryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds)) };

    private static class Status
    {
        public const int BadRequest = 400;
        public const int Unauthorized = 401;
        public const int Forbidden = 403;
        public const int NotFound = 404;
        public const int Conflict = 409;
        public const int Locked = 423;
        public const int BadGateway = 502;
    }
}
