using BeyondMovement.Infrastructure;
using BeyondMovement.Infrastructure.Calendly;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// With no Calendly token there is nothing to reconcile. A run must end quietly rather than record
/// a failure, log an error and be retried - which, every 15 minutes, buries real errors in noise.
/// </summary>
public sealed class CalendlyNotConfiguredTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Reconciliation_without_a_token_is_skipped_and_records_nothing()
    {
        using var scope = factory.Services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<CalendlySynchronizationJobs>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await jobs.ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, await db.CalendlyReconciliationRuns.CountAsync());
    }
}
