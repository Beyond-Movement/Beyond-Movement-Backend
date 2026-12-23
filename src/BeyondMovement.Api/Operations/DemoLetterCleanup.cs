using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Operations;

/// <summary>
/// Removes letters sealed on the demo clock (<c>Letters__DemoHours</c>/<c>DemoMinutes</c>), with
/// their photos, so the athletes who tried the demo start again on the real calendar. A letter
/// sealed on the calendar is never touched: only <c>DemoClock</c> letters are selected.
/// </summary>
public static class DemoLetterCleanup
{
    public static async Task<int> RunAsync(IServiceProvider services, ILogger logger, bool apply, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var letters = await db.Letters.Where(x => x.DemoClock).ToListAsync(ct);
        foreach (var letter in letters)
        {
            logger.LogInformation(
                "Demo letter: athlete {AthleteUserId}, year {Year}, sealed {SealedAtUtc:O}, {PhotoCount} photo(s)",
                letter.AthleteUserId, letter.Year, letter.SealedAtUtc, letter.PhotoKeys.Count);
        }

        if (!apply)
        {
            logger.LogInformation("Dry run: {Count} demo letter(s) would be deleted; nothing changed", letters.Count);
            return 0;
        }

        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        foreach (var key in letters.SelectMany(x => x.PhotoKeys))
        {
            try
            {
                await storage.DeleteAsync(key, ct);
            }
            catch (StorageUnavailableException ex)
            {
                logger.LogWarning(ex, "Could not delete letter photo {Key}", key);
            }
        }

        db.Letters.RemoveRange(letters);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Deleted {Count} demo letter(s)", letters.Count);
        return 0;
    }
}
