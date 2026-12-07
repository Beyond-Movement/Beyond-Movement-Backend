namespace BeyondMovement.Modules.Scheduling.Calendly;

/// <summary>
/// Compares this API's sessions with Calendly right now, while the caller waits, and says what
/// changed. The Admin's "Sync Calendly" uses it: queueing the work and re-reading the sessions a
/// moment later showed the old schedule whenever Calendly answered slower than that moment.
/// </summary>
public interface ICalendlyReconciler
{
    /// <returns>What the run found, or null when no Calendly token is configured.</returns>
    Task<CalendlySyncSummary?> ReconcileNowAsync(CancellationToken ct);
}

/// <param name="InviteesSeen">Calendly bookings in the window that was compared.</param>
/// <param name="Created">Bookings that became new sessions.</param>
/// <param name="Updated">Sessions that moved to a new time.</param>
/// <param name="Cancelled">Sessions cancelled because Calendly cancelled them.</param>
/// <param name="Unmatched">
/// Bookings that could not become sessions - most often booked with an email that belongs to no
/// athlete - plus local sessions Calendly no longer returns. Each needs a person to look at it.
/// </param>
public sealed record CalendlySyncSummary(int InviteesSeen, int Created, int Updated, int Cancelled, int Unmatched);
