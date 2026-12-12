using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using BeyondMovement.Modules.Identity.Services;
using BeyondMovement.SharedKernel;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace BeyondMovement.Api.Reports;

/// <summary>
/// On the 1st of each month, emails every coach the report for the month that just ended.
/// </summary>
public sealed class MonthlyReportJob(
    AppDbContext db,
    MonthlyReportReader reader,
    IEmailSender email,
    IClock clock,
    ILogger<MonthlyReportJob> logger)
{
    public const string RecurringJobId = "reports:monthly";

    /// <summary>08:00 on the 1st, in <see cref="ScheduleTimeZone"/>.</summary>
    public const string Cron = "0 8 1 * *";

    public const string ScheduleTimeZone = "Africa/Cairo";

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var coaches = await db.Users.AsNoTracking()
            .Where(x => x.Role == UserRole.Admin && x.Status == UserStatus.Active)
            .Select(x => new { x.CoachId, x.Email })
            .ToListAsync(ct);

        var sent = 0;
        foreach (var coach in coaches)
        {
            try
            {
                // The month before the coach's current one: run on the 1st, that is the month
                // that has just ended.
                var zone = await reader.ZoneOfAsync(coach.CoachId, ct);
                var local = TimeZoneInfo.ConvertTimeFromUtc(
                    DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc), zone);
                var month = new DateTime(local.Year, local.Month, 1).AddMonths(-1);

                await SendAsync(coach.CoachId, coach.Email, month.Year, month.Month, ct);
                sent++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One coach's failure must not stop the others' reports.
                logger.LogError(exception, "Monthly report for coach {CoachId} failed", coach.CoachId);
            }
        }

        return sent;
    }

    public async Task SendAsync(Guid coachId, string to, int year, int month, CancellationToken ct)
    {
        var report = await reader.ReadAsync(coachId, year, month, ct);
        var title = MonthlyReportFormat.MonthTitle(year, month);
        await email.SendAsync(new EmailMessage(
            to,
            report.MonthToDate
                ? $"Your {title} report so far — Beyond Movement"
                : $"Your {title} report — Beyond Movement",
            MonthlyReportRenderer.Html(report),
            MonthlyReportRenderer.PlainText(report),
            [new EmailAttachment(
                MonthlyReportExcel.FileName(year, month),
                MonthlyReportExcel.ContentType,
                MonthlyReportExcel.Build(report))]), ct);
    }
}
