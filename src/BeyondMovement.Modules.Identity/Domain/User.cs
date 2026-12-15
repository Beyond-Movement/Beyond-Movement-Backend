namespace BeyondMovement.Modules.Identity.Domain;

public sealed class User
{
    public const int MaxFailedLoginAttempts = 5;
    public const int LockoutMinutes = 15;

    public Guid Id { get; private set; } = Guid.NewGuid();
    public UserRole Role { get; private set; }
    public string Email { get; private set; } = null!;
    public string? PasswordHash { get; private set; }
    public string? GoogleSubjectId { get; private set; }

    /// <summary>
    /// Null for an athlete who has registered but not finished Complete Profile — registration
    /// establishes authentication only. Never null once <see cref="ProfileCompleted"/> is true;
    /// <see cref="MarkProfileCompleted"/> enforces that.
    /// </summary>
    public string? FullName { get; private set; }
    public string? Phone { get; private set; }
    public UserStatus Status { get; private set; } = UserStatus.Active;
    public string TimeZone { get; private set; } = "UTC";
    public string? UiPreferences { get; private set; }            // jsonb — athlete-list sort order
    public string? NotificationPreferences { get; private set; }  // jsonb
    public Guid CoachId { get; private set; }                     // always the single admin in v1
    public int FailedLoginAttempts { get; private set; }
    public DateTime? LockedOutUntilUtc { get; private set; }
    public DateTime? LastLoginAtUtc { get; private set; }

    /// <summary>
    /// Set when the athlete finishes Complete Profile. Null means the app must route them
    /// there instead of Home. The Admin has no such step, so it is set at creation.
    /// </summary>
    public DateTime? ProfileCompletedAtUtc { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    public bool ProfileCompleted => ProfileCompletedAtUtc is not null;

    private User() { }   // EF Core needs this

    /// <param name="timeZone">
    /// The coach's own zone, which is the one the Admin dashboard computes week, month and year
    /// boundaries in. Optional, and <b>defaults to UTC</b> exactly as the property does, so this
    /// stays a deliberate act of provisioning rather than a silent default that would also reach
    /// athletes. Supplied from <c>Seed:AdminTimeZone</c> when the Admin is seeded.
    /// </param>
    public static User CreateAdmin(
        string email, string fullName, string passwordHash, DateTime nowUtc, string? timeZone = null)
    {
        var user = new User
        {
            Role = UserRole.Admin,
            Email = email.ToLowerInvariant(),
            FullName = fullName,
            PasswordHash = passwordHash,
            Status = UserStatus.Active,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            ProfileCompletedAtUtc = nowUtc   // the Admin has no Complete Profile step
        };

        if (!string.IsNullOrWhiteSpace(timeZone))
            user.TimeZone = timeZone.Trim();

        user.CoachId = user.Id;
        return user;
    }

    /// <summary>
    /// Created by redeeming an invitation — the only way an athlete enters the platform (BR-01).
    /// Either a password hash or a Google subject must be supplied; the caller decides which,
    /// because Create Account offers both.
    /// </summary>
    /// <param name="fullName">
    /// Google's display name where sign-in supplied one, otherwise null. It is a prefill for
    /// Complete Profile, not an answer: registration does not ask for a name, and the athlete
    /// confirms or replaces this before the profile can be marked complete.
    /// </param>
    public static User CreateAthlete(
        string email, string? fullName, string? passwordHash, string? googleSubjectId,
        Guid coachId, DateTime nowUtc)
    {
        if (passwordHash is null && googleSubjectId is null)
            throw new ArgumentException("An athlete needs either a password or a Google account.");

        return new User
        {
            Role = UserRole.Athlete,
            Email = email.ToLowerInvariant(),
            FullName = fullName,
            PasswordHash = passwordHash,
            GoogleSubjectId = googleSubjectId,
            Status = UserStatus.Active,
            CoachId = coachId,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
            // ProfileCompletedAtUtc stays null: Complete Profile has not happened yet.
        };
    }

    /// <summary>
    /// A parent or guardian, created by redeeming a parent invitation. Linked to their children
    /// outside this module (Athletes' ParentLinks). Like an athlete, completes their profile (a
    /// name) after registering.
    /// </summary>
    public static User CreateParent(
        string email, string? fullName, string? passwordHash, string? googleSubjectId,
        Guid coachId, DateTime nowUtc)
    {
        if (passwordHash is null && googleSubjectId is null)
            throw new ArgumentException("A parent needs either a password or a Google account.");

        return new User
        {
            Role = UserRole.Parent,
            Email = email.ToLowerInvariant(),
            FullName = fullName,
            PasswordHash = passwordHash,
            GoogleSubjectId = googleSubjectId,
            Status = UserStatus.Active,
            CoachId = coachId,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };
    }

    /// <summary>
    /// Rejects a blank name rather than storing one. <see cref="MarkProfileCompleted"/> keeps
    /// the "completed implies named" invariant at the moment of completion, but this is the only
    /// mutator that could break it <em>afterwards</em> — an Admin editing their profile down to
    /// an empty name would leave <see cref="ProfileCompleted"/> true with no name behind it, and
    /// the mobile app treats that pair as an invariant rather than re-checking it. Endpoints
    /// validate first, so reaching here blank is a bug in the caller, not bad input.
    /// </summary>
    public void SetFullName(string fullName, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            throw new ArgumentException("A full name cannot be blank.", nameof(fullName));

        FullName = fullName.Trim();
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>
    /// The contact number, for Admin and athlete alike. Optional, and blank is stored as null
    /// rather than as an empty string — the contract says null for "not given", and "" would
    /// render as a phone number that is set but empty.
    /// <para>
    /// Stored in E.164 whatever formatting it arrived in; <see cref="PhonePolicy"/> is the one
    /// place that parses. Endpoints validate first, so an unparseable number reaching here is a
    /// bug in the caller and throws rather than being stored as typed.
    /// </para>
    /// </summary>
    public void SetPhone(string? phone, DateTime nowUtc)
    {
        Phone = PhonePolicy.Normalize(phone);
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>
    /// The zone the Admin dashboard computes week, month and year boundaries in.
    /// <para>
    /// Kept in step with the device rather than chosen in a settings screen: the app detects the
    /// zone and calls the endpoint only when it differs from what <c>/auth/me</c> returned, so a
    /// coach who travels gets correct period boundaries without ever being asked. The value is
    /// stored exactly as the caller sent it — see <c>TimeZoneId.TryNormalize</c> for why that,
    /// and not <c>TimeZoneInfo.Id</c>, is what makes that comparison settle.
    /// </para>
    /// <para>
    /// Validation lives at the boundary, not here: the only reader falls back to UTC silently,
    /// so an unresolvable id must be refused before it is written. Reaching here with one is a
    /// bug in the caller.
    /// </para>
    /// </summary>
    public void SetTimeZone(string timeZone, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
            throw new ArgumentException("A time zone cannot be blank.", nameof(timeZone));

        TimeZone = timeZone.Trim();
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>
    /// The single place <see cref="ProfileCompleted"/> becomes true, which is what makes the
    /// guarantee the mobile app relies on enforceable: a completed profile always has a name.
    /// Reaching here without one is a bug in the caller, not bad input, so it throws rather
    /// than returning a validation failure — the endpoint validates the request first.
    /// </summary>
    public void MarkProfileCompleted(DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(FullName))
            throw new InvalidOperationException(
                "A profile cannot be marked complete without a full name.");

        ProfileCompletedAtUtc ??= nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>
    /// Links a Google account to this user. Google sign-in authenticates an existing account;
    /// it never creates one (BR-01), so linking is the only thing it may do to the user record.
    /// </summary>
    public void LinkGoogleAccount(string googleSubjectId, DateTime nowUtc)
    {
        GoogleSubjectId = googleSubjectId;
        UpdatedAtUtc = nowUtc;
    }

    public bool IsLockedOut(DateTime nowUtc) => LockedOutUntilUtc is not null && LockedOutUntilUtc > nowUtc;

    public void RecordFailedLogin(DateTime nowUtc)
    {
        FailedLoginAttempts++;
        if (FailedLoginAttempts >= MaxFailedLoginAttempts)
            LockedOutUntilUtc = nowUtc.AddMinutes(LockoutMinutes);
        UpdatedAtUtc = nowUtc;
    }

    public void RecordSuccessfulLogin(DateTime nowUtc)
    {
        FailedLoginAttempts = 0;
        LockedOutUntilUtc = null;
        LastLoginAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    public void SetPasswordHash(string passwordHash, DateTime nowUtc)
    {
        PasswordHash = passwordHash;
        FailedLoginAttempts = 0;
        LockedOutUntilUtc = null;
        UpdatedAtUtc = nowUtc;
    }

    public void Pause(DateTime nowUtc)      { Status = UserStatus.Paused; UpdatedAtUtc = nowUtc; }
    public void Reactivate(DateTime nowUtc) { Status = UserStatus.Active; UpdatedAtUtc = nowUtc; }

    /// <summary>
    /// The athlete-list sort order, read out of the <c>UiPreferences</c> json document.
    /// <para>
    /// It belongs to the <em>coach</em> doing the sorting, never to the athlete being sorted —
    /// a distinction that would otherwise surface only as preferences behaving oddly.
    /// </para>
    /// </summary>
    public AthleteListSort? AthleteListSort => UiPreferencesDocument.Read(UiPreferences).AthleteListSort;

    public void SetAthleteListSort(AthleteListSort sort, DateTime nowUtc)
    {
        UiPreferences = UiPreferencesDocument.Read(UiPreferences) with { AthleteListSort = sort };
        UpdatedAtUtc = nowUtc;
    }
}
