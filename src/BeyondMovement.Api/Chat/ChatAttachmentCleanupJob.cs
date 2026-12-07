using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Storage;
using BeyondMovement.Modules.Chat.Domain;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Chat;

/// <summary>
/// Removes chat uploads nobody will ever send: an upload URL issued, the window closed, no message.
/// Objects first, rows second, so a storage key is never lost while its object still exists. A
/// storage failure leaves the row for the next run. Every 30 minutes, like the session note job.
/// </summary>
public sealed class ChatAttachmentCleanupJob(
    AppDbContext db, IObjectStorage storage, IClock clock, ILogger<ChatAttachmentCleanupJob> logger)
{
    public const string RecurringJobId = "chat-attachment-cleanup";
    public const int BatchSize = 200;

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var cutoff = now - ChatService.CompletionGrace;

        var abandoned = await db.ChatAttachments
            .Where(x => x.Status == ChatAttachmentStatus.Pending && x.UploadExpiresAtUtc < cutoff)
            .OrderBy(x => x.CreatedAtUtc)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var attachment in abandoned) attachment.MarkForDeletion(now);
        if (abandoned.Count > 0) await db.SaveChangesAsync(ct);

        var doomed = await db.ChatAttachments
            .Where(x => x.Status == ChatAttachmentStatus.Deleting)
            .OrderBy(x => x.DeletionRequestedAtUtc)
            .Take(BatchSize)
            .ToListAsync(ct);

        var purged = 0;
        foreach (var attachment in doomed)
        {
            try
            {
                await storage.DeleteAsync(attachment.StorageKey, ct);
            }
            catch (StorageUnavailableException)
            {
                continue;
            }

            db.ChatAttachments.Remove(attachment);
            try
            {
                await db.SaveChangesAsync(ct);
                purged++;
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(attachment).State = EntityState.Detached;
            }
        }

        if (abandoned.Count > 0 || doomed.Count > 0)
            logger.LogInformation("Chat upload cleanup: {Retired} retired, {Purged} of {Doomed} purged",
                abandoned.Count, purged, doomed.Count);

        return purged;
    }
}
