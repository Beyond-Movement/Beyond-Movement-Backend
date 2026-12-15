using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Operations;

/// <summary>
/// Clears the testing data before go-live: every account but the coach's, and everything the
/// athletes and testing produced. Kept: the coach's account (and her sign-in, push and
/// notification settings), her "Beyond Movement Today" texts, her package catalogue and the
/// sports list.
/// <para>
/// Two commands. <see cref="OperatorCommands.ResetTestDataDryRun"/> only counts and lists.
/// <see cref="OperatorCommands.ResetTestData"/> deletes, in one transaction, and only when
/// <c>Reset__KeepAdminEmail</c> names an existing Admin and <c>Reset__Confirm</c> is
/// <see cref="ConfirmPhrase"/>. Uploaded files are removed afterwards, only those the deleted
/// rows point to.
/// </para>
/// </summary>
public static class TestDataReset
{
    public const string ConfirmPhrase = "DELETE-TEST-DATA";

    /// <summary>
    /// Emptied completely. Truncated together without CASCADE: if any table outside this list
    /// referred to one of them, Postgres refuses and nothing is deleted.
    /// </summary>
    public static readonly IReadOnlyList<string> WipedTables =
    [
        "ChatMessages", "ChatAttachments", "Conversations",
        "ObservationRequests", "FollowUpRequests", "SessionNoteAttachments", "SessionNotes", "SchedulingChanges",
        "SchedulingBookingOperations", "Sessions",
        "PackagePurchaseFeatures", "PackagePurchases", "PurchasedPackages", "AthletePackagePrices",
        "ParentLinks", "AthleteProfiles", "Invitations", "Expenses", "Announcements", "Notifications",
        "CalendlyWebhookEvents", "CalendlyUnmatchedBookings", "CalendlyReconciliationRuns",
        "AuditLogs", "PasswordResetTokens",
    ];

    /// <summary>Kept, except rows belonging to someone other than the coach.</summary>
    private static readonly IReadOnlyList<string> KeptTables =
        ["Users", "Quotes", "PackageOptions", "PackageOptionFeatures", "Sports", "RefreshTokens", "PushSubscriptions", "NotificationPreferences"];

    public static async Task<int> RunAsync(IServiceProvider services, ILogger logger, bool apply, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var keepEmail = config["Reset:KeepAdminEmail"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(keepEmail))
        {
            Console.WriteLine("Refused: set Reset__KeepAdminEmail to the coach's email (the one account to keep).");
            return 2;
        }

        if (apply && config["Reset:Confirm"] != ConfirmPhrase)
        {
            Console.WriteLine($"Refused: set Reset__Confirm={ConfirmPhrase} to delete. Nothing was changed.");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var keep = await db.Users.AsNoTracking()
            .Where(x => x.Email == keepEmail)
            .Select(x => new { x.Id, x.CoachId, x.Role, x.FullName })
            .SingleOrDefaultAsync(ct);
        if (keep is null || keep.Role != UserRole.Admin)
        {
            Console.WriteLine($"Refused: no Admin account has the email {keepEmail}. Nothing was changed.");
            return 2;
        }

        Console.WriteLine(apply ? "=== RESET TEST DATA ===" : "=== RESET TEST DATA: DRY RUN (nothing is changed) ===");
        Console.WriteLine($"Keeping: {keep.FullName} <{keepEmail}> (Admin)");
        Console.WriteLine();

        var others = await db.Users.AsNoTracking()
            .Where(x => x.Id != keep.Id)
            .OrderBy(x => x.Role).ThenBy(x => x.FullName)
            .Select(x => new { x.Role, x.FullName, x.Email, x.Status })
            .ToListAsync(ct);
        Console.WriteLine($"Accounts to delete: {others.Count}");
        foreach (var user in others)
            Console.WriteLine($"  - {user.Role,-8} {user.FullName ?? "(no name)",-30} {Mask(user.Email)}  {user.Status}");
        Console.WriteLine();

        Console.WriteLine("Emptied completely:");
        foreach (var table in WipedTables)
            Console.WriteLine($"  {table,-30} {await CountAsync(db, table, ct),6}");
        Console.WriteLine();

        var foreignQuotes = await db.Quotes.CountAsync(x => x.CoachId != keep.CoachId, ct);
        var foreignOptions = await db.PackageOptions.CountAsync(x => x.CoachId != keep.CoachId, ct);
        Console.WriteLine("Kept (the coach's own; other accounts' rows deleted):");
        Console.WriteLine($"  Beyond Movement Today texts   {await db.Quotes.CountAsync(x => x.CoachId == keep.CoachId, ct),6}   (other coaches': {foreignQuotes})");
        Console.WriteLine($"  Package catalogue             {await db.PackageOptions.CountAsync(x => x.CoachId == keep.CoachId, ct),6}   (other coaches': {foreignOptions})");
        Console.WriteLine($"  Sports                        {await db.Sports.CountAsync(ct),6}");
        Console.WriteLine($"  Her sign-ins / push devices   {await db.RefreshTokens.CountAsync(x => x.UserId == keep.Id, ct),6} / {await db.PushSubscriptions.CountAsync(x => x.UserId == keep.Id, ct)}");
        Console.WriteLine();

        // Calendly still holds these; its sync would bring them back for an athlete re-added
        // with the same email. They should be cancelled in Calendly.
        var now = DateTime.UtcNow;
        var calendly = await db.Sessions.AsNoTracking()
            .Where(x => x.Status == SessionStatus.Scheduled && x.CalendlyInviteeUri != null && x.ScheduledStartUtc > now)
            .OrderBy(x => x.ScheduledStartUtc)
            .Select(x => x.ScheduledStartUtc)
            .ToListAsync(ct);
        Console.WriteLine($"Upcoming test bookings that came from Calendly: {calendly.Count}");
        foreach (var start in calendly) Console.WriteLine($"  - {start:yyyy-MM-dd HH:mm} UTC");
        Console.WriteLine();

        var keys = await db.ChatAttachments.AsNoTracking().Select(x => x.StorageKey)
            .Concat(db.SessionNoteAttachments.AsNoTracking().Select(x => x.StorageKey))
            .Where(x => x != null)
            .ToListAsync(ct);
        Console.WriteLine($"Uploaded files to delete (chat and note attachments): {keys.Count}");

        if (!apply)
        {
            Console.WriteLine();
            Console.WriteLine("Dry run only. Nothing was changed.");
            return 0;
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // Table names come only from WipedTables, constants in this file.
            var truncate = "TRUNCATE " + string.Join(", ", WipedTables.Select(x => $"\"{x}\"")) + " RESTRICT";
            await db.Database.ExecuteSqlRawAsync(truncate, ct);
            await db.Quotes.Where(x => x.CoachId != keep.CoachId).ExecuteDeleteAsync(ct);
            await db.PackageOptions.Where(x => x.CoachId != keep.CoachId).ExecuteDeleteAsync(ct);
            // Their sign-ins, push devices and settings go with them (ON DELETE CASCADE).
            await db.Users.Where(x => x.Id != keep.Id).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
        }

        Console.WriteLine();
        Console.WriteLine("Database cleared. Deleting uploaded files...");
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var failed = 0;
        foreach (var key in keys)
        {
            try { await storage.DeleteAsync(key, ct); }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning(ex, "Could not delete stored file {Key}", key);
            }
        }
        Console.WriteLine($"Files deleted: {keys.Count - failed}, failed: {failed}");

        Console.WriteLine();
        Console.WriteLine("After:");
        foreach (var table in KeptTables.Concat(WipedTables))
            Console.WriteLine($"  {table,-30} {await CountAsync(db, table, ct),6}");
        Console.WriteLine("Done.");
        return 0;
    }

    /// <param name="table">One of this file's own table names, never input.</param>
    private static async Task<int> CountAsync(AppDbContext db, string table, CancellationToken ct)
    {
        var sql = "SELECT count(*)::int AS \"Value\" FROM \"" + table + "\"";
        return await db.Database.SqlQueryRaw<int>(sql).SingleAsync(ct);
    }

    /// <summary>"ahmed@gmail.com" as "ah***@gmail.com": enough to recognise, not to copy into logs.</summary>
    private static string Mask(string email)
    {
        var at = email.IndexOf('@');
        return at <= 2 ? "***" + email[Math.Max(at, 0)..] : email[..2] + "***" + email[at..];
    }
}
