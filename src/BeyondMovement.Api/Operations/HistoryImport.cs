using System.Text;
using System.Text.Json;
using BeyondMovement.Api.Dashboard;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Athletes.Domain;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Packages.Domain;
using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Operations;

/// <summary>
/// Brings athletes' records from before the app into it, <b>as history only</b>: completed
/// packages, the current package and the sessions already used from it. Nothing is paid
/// (price 0, no purchase, so Finance never sees it), and every row is marked Imported, so the
/// coach's dashboard hours and monthly report leave it out.
/// <para>
/// Matched by email to athletes who have already signed up; anyone else is skipped and picked up
/// by a later run. An athlete who already has any package in the app is never touched, which is
/// also what makes a second run safe. All-or-nothing: one transaction.
/// </para>
/// <para>
/// The data comes in <c>Import__Data</c> (base64 JSON, see <see cref="ImportFile"/>), so no
/// athlete's details live in the repository. <see cref="OperatorCommands.ImportHistoryDryRun"/>
/// reports and changes nothing; <see cref="OperatorCommands.ImportHistory"/> also needs
/// <c>Import__Confirm</c> = <see cref="ConfirmPhrase"/>.
/// </para>
/// </summary>
public static class HistoryImport
{
    public const string ConfirmPhrase = "IMPORT-HISTORY";

    /// <summary>When a session's time is not known: midday in the coach's zone.</summary>
    public static readonly TimeOnly DefaultSessionTime = new(12, 0);
    public const int SessionMinutes = 60;

    public sealed record ImportFile(List<ImportAthlete> Athletes);

    /// <param name="History">Packages finished before the current one, e.g. 2 x Beyond.</param>
    /// <param name="Current">The package in use now; null when there is none.</param>
    /// <param name="ParentEmail">
    /// A parent to set up for the athlete: invited WITHOUT an email (the coach sends the code from
    /// the athlete's Parents section, with Resend), or linked at once if they already have a
    /// parent account.
    /// </param>
    public sealed record ImportAthlete(string Name, string Email, List<ImportHistory>? History, ImportCurrent? Current,
        string? ParentEmail = null);

    /// <param name="Type">The catalogue package's name: Basic or Beyond.</param>
    public sealed record ImportHistory(string Type, int Count);

    /// <param name="PaidOn">The last payment date (yyyy-MM-dd); null for a sponsored package.</param>
    /// <param name="Sponsored">A Beyond package given without payment.</param>
    /// <param name="Sessions">Sessions already used from it.</param>
    public sealed record ImportCurrent(string Type, DateOnly? PaidOn, bool Sponsored, List<ImportSession>? Sessions);

    /// <param name="Type">Online or FaceToFace.</param>
    public sealed record ImportSession(DateOnly Date, DeliveryType Type);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(IServiceProvider services, ILogger logger, bool apply, CancellationToken ct)
    {
        var config = services.GetRequiredService<IConfiguration>();
        ImportFile? file;
        try
        {
            var raw = config["Import:Data"];
            if (string.IsNullOrWhiteSpace(raw)) { Console.WriteLine("Refused: set Import__Data (base64 JSON)."); return 2; }
            file = JsonSerializer.Deserialize<ImportFile>(Encoding.UTF8.GetString(Convert.FromBase64String(raw.Trim())), Json);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            Console.WriteLine($"Refused: Import__Data is not base64 JSON in the expected shape ({ex.Message}).");
            return 2;
        }
        if (file?.Athletes is not { Count: > 0 }) { Console.WriteLine("Refused: no athletes in Import__Data."); return 2; }
        if (apply && config["Import:Confirm"] != ConfirmPhrase)
        {
            Console.WriteLine($"Refused: set Import__Confirm={ConfirmPhrase} to import. Nothing was changed.");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);

        Console.WriteLine(apply ? "=== IMPORT HISTORY ===" : "=== IMPORT HISTORY: DRY RUN (nothing is changed) ===");
        var plans = new List<Action>();
        int ready = 0, skipped = 0, problems = 0;

        foreach (var row in file.Athletes)
        {
            var email = row.Email.Trim().ToLowerInvariant();
            var label = $"{row.Name} <{Mask(email)}>";
            var athlete = await (
                from user in db.Users.AsNoTracking()
                where user.Email == email && user.Role == UserRole.Athlete
                join profile in db.AthleteProfiles.AsNoTracking() on user.Id equals profile.UserId
                select new { ProfileId = profile.Id, profile.CoachId, user.Id }).SingleOrDefaultAsync(ct);
            if (athlete is null)
            {
                Console.WriteLine($"SKIP    {label}: not signed up yet (or no athlete with this email).");
                skipped++;
                continue;
            }
            // The parent first, whatever happens to the packages below: it has its own once-only rule.
            if (!string.IsNullOrWhiteSpace(row.ParentEmail))
            {
                var parentEmail = row.ParentEmail.Trim().ToLowerInvariant();
                var who = $"parent <{Mask(parentEmail)}> for {row.Name}";
                var existing = await db.Users.AsNoTracking()
                    .Where(x => x.Email == parentEmail && x.Status != UserStatus.Deleted)
                    .Select(x => new { x.Id, x.Role, x.CoachId }).FirstOrDefaultAsync(ct);
                if (parentEmail == email)
                {
                    Console.WriteLine($"PROBLEM {who}: the parent's email is the athlete's own.");
                    problems++;
                }
                else if (existing is not null && (existing.Role != UserRole.Parent || existing.CoachId != athlete.CoachId))
                {
                    Console.WriteLine($"PROBLEM {who}: this email already has an athlete or coach account.");
                    problems++;
                }
                else if (existing is not null)
                {
                    if (await db.ParentLinks.AnyAsync(x => x.ParentUserId == existing.Id && x.AthleteProfileId == athlete.ProfileId, ct))
                        Console.WriteLine($"PARENT  {who}: already linked. Nothing to do.");
                    else
                    {
                        Console.WriteLine($"PARENT  {who}: has a parent account; will be linked (no email).");
                        var (parentId, coach, child) = (existing.Id, athlete.CoachId, athlete.ProfileId);
                        plans.Add(() => db.ParentLinks.Add(ParentLink.Create(coach, parentId, child, now)));
                    }
                }
                else if (await db.Invitations.AnyAsync(x => x.Email == parentEmail && x.Status == InvitationStatus.Pending
                             && x.Role == UserRole.Athlete, ct))
                {
                    Console.WriteLine($"PROBLEM {who}: this email has a pending athlete invitation.");
                    problems++;
                }
                else if (await db.Invitations.AnyAsync(x => x.Email == parentEmail && x.Status == InvitationStatus.Pending
                             && x.Role == UserRole.Parent && x.AthleteProfileId == athlete.ProfileId, ct))
                {
                    Console.WriteLine($"PARENT  {who}: already invited. Nothing to do.");
                }
                else
                {
                    Console.WriteLine($"PARENT  {who}: will be set up as Invited, NOT emailed (the coach sends it with Resend).");
                    var (coach, child) = (athlete.CoachId, athlete.ProfileId);
                    plans.Add(() => db.Invitations.Add(Invitation.CreateForParent(parentEmail,
                        tokens.Hash(InvitationCode.Normalize(InvitationCode.Generate())), coach, coach, child, now)));
                }
            }

            if (await db.PurchasedPackages.AnyAsync(x => x.AthleteProfileId == athlete.ProfileId, ct))
            {
                Console.WriteLine($"SKIP    {label}: already has packages in the app (imported before, or added by the coach). Not touched.");
                skipped++;
                continue;
            }

            var catalogue = await db.PackageOptions.AsNoTracking().Include(PackageOption.FeaturesNavigation)
                .Where(x => x.CoachId == athlete.CoachId).ToListAsync(ct);
            // The live package of that name, before an archived one of the same name.
            PackageOption? Option(string type) => catalogue.OrderBy(x => x.IsArchived).FirstOrDefault(x =>
                string.Equals(x.Name.Trim(), type.Trim(), StringComparison.OrdinalIgnoreCase));

            var errors = new List<string>();
            foreach (var h in row.History ?? [])
                if (Option(h.Type) is null) errors.Add($"no catalogue package named \"{h.Type}\"");
                else if (h.Count is < 1 or > 20) errors.Add($"history count {h.Count} for {h.Type}");
            var current = row.Current;
            var currentOption = current is null ? null : Option(current.Type);
            if (current is not null && currentOption is null) errors.Add($"no catalogue package named \"{current.Type}\"");
            var sessions = current?.Sessions ?? [];
            if (currentOption is not null && sessions.Count > currentOption.Sessions)
                errors.Add($"{sessions.Count} sessions used but {currentOption.Name} has {currentOption.Sessions}");
            if (sessions.Any(x => x.Date > today)) errors.Add("a session date is in the future");
            if (sessions.Any(x => x.Type is not (DeliveryType.Online or DeliveryType.FaceToFace))) errors.Add("a session is not Online or FaceToFace");
            if (current is { Sponsored: false, PaidOn: null }) errors.Add("current package has no payment date and is not sponsored");
            if (errors.Count > 0)
            {
                Console.WriteLine($"PROBLEM {label}: {string.Join("; ", errors)}");
                problems++;
                continue;
            }

            var historyText = string.Join(", ", (row.History ?? []).Select(h => $"{h.Count} x {Option(h.Type)!.Name}"));
            var currentText = current is null ? "none"
                : $"{currentOption!.Name}{(current.Sponsored ? " (sponsored, unpaid)" : $" from {current.PaidOn:d MMM yyyy}")}, " +
                  $"{sessions.Count}/{currentOption.Sessions} used" +
                  (sessions.Count > 0 ? $": {string.Join(", ", sessions.Select(s => $"{s.Date:d MMM} {(s.Type == DeliveryType.Online ? "Online" : "Face-to-face")}"))}" : "");
            Console.WriteLine($"READY   {label}: history [{(historyText.Length == 0 ? "none" : historyText)}]; current: {currentText}.");
            ready++;

            var zone = DashboardPeriods.Resolve(await db.Users.AsNoTracking().Where(x => x.Id == athlete.CoachId)
                .Select(x => x.TimeZone).SingleOrDefaultAsync(ct));
            var a = athlete;
            plans.Add(() => Build(db, a.CoachId, a.ProfileId, row, catalogue, currentOption, zone, today, now));
        }

        Console.WriteLine();
        Console.WriteLine($"Ready: {ready}. Skipped: {skipped}. Problems: {problems}.");
        if (!apply)
        {
            Console.WriteLine("Dry run only. Nothing was changed.");
            return problems > 0 ? 3 : 0;
        }
        if (problems > 0)
        {
            Console.WriteLine("Refused: fix the problems above first. Nothing was changed.");
            return 3;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var plan in plans) plan();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        Console.WriteLine($"Imported {ready} athletes' history, and the parents listed above.");
        logger.LogInformation("History imported for {Count} athletes", ready);
        return 0;
    }

    private static void Build(AppDbContext db, Guid coachId, Guid profileId, ImportAthlete row,
        List<PackageOption> catalogue, PackageOption? currentOption, TimeZoneInfo zone, DateOnly today, DateTime now)
    {
        PackageOption OptionOf(string type) => catalogue.OrderBy(x => x.IsArchived).First(x =>
            string.Equals(x.Name.Trim(), type.Trim(), StringComparison.OrdinalIgnoreCase));
        const string note = "Imported from the coach's records from before the app.";

        // Finished packages. Their real dates are not known: placed one after another, ending the
        // day before the current package, so the history reads in order.
        var anchor = row.Current?.PaidOn ?? today;
        var finished = (row.History ?? []).SelectMany(h => Enumerable.Repeat(OptionOf(h.Type), h.Count)).ToList();
        for (var i = 0; i < finished.Count; i++)
        {
            var option = finished[i];
            var start = anchor.AddDays(-30 * (finished.Count - i));
            var package = PurchasedPackage.Purchase(coachId, profileId, option.Id, option.Name, option.Sessions,
                option.FeatureCodes, 0, start, start.AddDays(29), note, now);
            for (var used = 0; used < option.Sessions; used++) package.Consume(1, now);
            package.MarkImported();
            db.PurchasedPackages.Add(package);
        }

        if (row.Current is not { } current || currentOption is null) return;

        var startDate = current.PaidOn ?? today;
        var currentPackage = PurchasedPackage.Purchase(coachId, profileId, currentOption.Id, currentOption.Name,
            currentOption.Sessions, currentOption.FeatureCodes, 0, startDate, null,
            current.Sponsored ? $"Sponsored. {note}" : note, now);
        currentPackage.MarkImported();
        db.PurchasedPackages.Add(currentPackage);

        foreach (var s in (current.Sessions ?? []).OrderBy(x => x.Date))
        {
            var startUtc = TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(s.Date.ToDateTime(DefaultSessionTime), DateTimeKind.Unspecified), zone);
            var session = Session.CreateManual(coachId, profileId, startUtc, startUtc.AddMinutes(SessionMinutes), s.Type,
                s.Type == DeliveryType.Online ? "Online" : null, now);
            session.Resolve(SessionStatus.Attended, 1, coachId, now);
            currentPackage.Consume(1, now);
            session.AttachToPackage(currentPackage.Id, currentPackage.UsedSessions);
            session.MarkImported();
            db.Sessions.Add(session);
        }
    }

    private static string Mask(string email)
    {
        var at = email.IndexOf('@');
        return at <= 2 ? "***" + email[Math.Max(at, 0)..] : email[..2] + "***" + email[at..];
    }
}
