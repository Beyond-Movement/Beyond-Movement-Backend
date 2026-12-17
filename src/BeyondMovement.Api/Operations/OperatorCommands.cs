using BeyondMovement.Api.Seeding;
using BeyondMovement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Operations;

/// <summary>
/// One-off commands a deployment runs as a separate container from the same image, for
/// example an ECS task whose command is <c>migrate</c>. Each does its job and exits with 0 on
/// success; the web server never starts.
/// <para>
/// This is how a deployed database is changed. The API never migrates or seeds itself on
/// startup outside Development, because an app that migrates itself can rewrite a database
/// nobody meant to touch - a deploy step is deliberate, visible and can be stopped.
/// </para>
/// </summary>
public static class OperatorCommands
{
    /// <summary>Applies every pending EF Core migration.</summary>
    public const string Migrate = "migrate";

    /// <summary>
    /// Creates the first Admin from <c>Seed:AdminEmail</c>, <c>Seed:AdminPassword</c>,
    /// <c>Seed:AdminFullName</c> and <c>Seed:AdminTimeZone</c>. Does nothing when an Admin
    /// already exists, so running it twice is safe.
    /// </summary>
    public const string SeedAdmin = "seed-admin";

    /// <summary>Prints a fresh VAPID key pair for Web Push. Touches nothing.</summary>
    public const string VapidKeys = "vapid-keys";

    /// <summary>Lists what <see cref="ResetTestData"/> would delete and keep. Changes nothing.</summary>
    public const string ResetTestDataDryRun = "reset-test-data-dry-run";

    /// <summary>Deletes the testing data; see <see cref="TestDataReset"/>. Needs two settings to run.</summary>
    public const string ResetTestData = "reset-test-data";

    /// <summary>Lists what <see cref="ImportHistory"/> would bring in. Changes nothing.</summary>
    public const string ImportHistoryDryRun = "import-history-dry-run";

    /// <summary>Imports athletes' records from before the app, as history only; see <see cref="HistoryImport"/>.</summary>
    public const string ImportHistory = "import-history";

    /// <summary>Sets Finance's All Time opening balance; see <see cref="CoachTools"/>.</summary>
    public const string SetOpeningBalance = "set-opening-balance";

    /// <summary>Prints the full email of named accounts. Read-only; see <see cref="CoachTools"/>.</summary>
    public const string LookupAccounts = "lookup-accounts";

    /// <summary>What athletes would have from their past sessions under the points rules. Read-only; see <see cref="CoachTools"/>.</summary>
    public const string PointsPreview = "points-preview";

    /// <summary>Lists what <see cref="PointsBackfill"/> would pay. Changes nothing.</summary>
    public const string PointsBackfillDryRun = "points-backfill-dry-run";

    /// <summary>Pays points for every session attended in the app since launch. Needs Points__Confirm=BACKFILL-POINTS.</summary>
    public const string PointsBackfill = "points-backfill";

    /// <summary>The command named by <paramref name="args"/>, or null when the API should start.</summary>
    public static string? Find(string[] args) =>
        args is [var only] && only is Migrate or SeedAdmin or VapidKeys or ResetTestDataDryRun or ResetTestData
                or ImportHistoryDryRun or ImportHistory or SetOpeningBalance or LookupAccounts or PointsPreview
                or PointsBackfillDryRun or PointsBackfill
            ? only
            : null;

    /// <returns>The process exit code: 0 on success, non-zero on failure.</returns>
    public static async Task<int> RunAsync(
        string command, IServiceProvider services, CancellationToken ct = default)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(OperatorCommands));
        try
        {
            return command switch
            {
                Migrate => await MigrateAsync(services, logger, ct),
                SeedAdmin => await SeedAdminAsync(services, logger, ct),
                VapidKeys => PrintVapidKeys(),
                ResetTestDataDryRun => await TestDataReset.RunAsync(services, logger, apply: false, ct),
                ResetTestData => await TestDataReset.RunAsync(services, logger, apply: true, ct),
                ImportHistoryDryRun => await HistoryImport.RunAsync(services, logger, apply: false, ct),
                ImportHistory => await HistoryImport.RunAsync(services, logger, apply: true, ct),
                SetOpeningBalance => await CoachTools.SetOpeningBalanceAsync(services, logger, ct),
                LookupAccounts => await CoachTools.LookupAccountsAsync(services, ct),
                PointsPreview => await CoachTools.PointsPreviewAsync(services, ct),
                PointsBackfillDryRun => await CoachTools.PointsBackfillAsync(services, apply: false, ct),
                PointsBackfill => await CoachTools.PointsBackfillAsync(services, apply: true, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(command), command, "Unknown command."),
            };
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Operator command {Command} failed", command);
            return 1;
        }
    }

    private static int PrintVapidKeys()
    {
        var (publicKey, privateKey) = BeyondMovement.Infrastructure.Push.VapidKeyGenerator.Generate();

        // Standard output, not the logger: these are for the operator to copy, and the private key
        // must not end up in CloudWatch.
        Console.WriteLine("Push__Vapid__PublicKey=" + publicKey);
        Console.WriteLine("Push__Vapid__PrivateKey=" + privateKey + "   (secret)");
        Console.WriteLine("Push__Vapid__Subject=mailto:<a monitored address>");
        Console.WriteLine();
        Console.WriteLine("Changing the pair later invalidates every browser's subscription; users then re-enable push.");
        return 0;
    }

    private static async Task<int> MigrateAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database;

        var pending = (await database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0)
        {
            logger.LogInformation("Database is up to date; no migrations to apply");
            return 0;
        }

        logger.LogInformation("Applying {Count} migration(s): {Migrations}", pending.Count, pending);
        await database.MigrateAsync(ct);
        logger.LogInformation("Applied {Count} migration(s)", pending.Count);
        return 0;
    }

    private static async Task<int> SeedAdminAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var outcome = await services.SeedAdminAsync(ct);

        switch (outcome)
        {
            case AdminSeedOutcome.Created:
                return 0;
            case AdminSeedOutcome.AlreadyExists:
                logger.LogInformation("An Admin already exists; nothing to do");
                return 0;
            default:
                // A deliberate run that creates nobody is a failure, so the deploy step says so.
                logger.LogError(
                    "No Admin exists and Seed:AdminEmail / Seed:AdminPassword are not configured. " +
                    "Provide them to this one-off task (Seed__AdminEmail, Seed__AdminPassword).");
                return 1;
        }
    }
}
