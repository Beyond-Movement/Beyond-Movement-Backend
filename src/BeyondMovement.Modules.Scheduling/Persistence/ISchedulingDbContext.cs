using BeyondMovement.Modules.Scheduling.Domain;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Modules.Scheduling.Persistence;

public interface ISchedulingDbContext
{
    DbSet<Session> Sessions { get; }
    DbSet<SessionNote> SessionNotes { get; }
    DbSet<SessionNoteAttachment> SessionNoteAttachments { get; }
    DbSet<ObservationRequest> ObservationRequests { get; }
    DbSet<CalendlyWebhookEvent> CalendlyWebhookEvents { get; }
    DbSet<BookingOperation> BookingOperations { get; }
    DbSet<SchedulingChange> SchedulingChanges { get; }
    DbSet<CalendlyUnmatchedBooking> CalendlyUnmatchedBookings { get; }
    DbSet<CalendlyReconciliationRun> CalendlyReconciliationRuns { get; }
    DbSet<BookingLink> BookingLinks { get; }
    Task<int> SaveChangesAsync(CancellationToken ct = default);
}
