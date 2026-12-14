using BeyondMovement.Api.Dashboard;
using BeyondMovement.Api.Notifications;

namespace BeyondMovement.UnitTests.Notifications;

/// <summary>Weeks run Sunday to Saturday; the reminder goes out on the Saturday before.</summary>
public class WeeklyBookingReminderTests
{
    private static readonly TimeZoneInfo Cairo = DashboardPeriods.Resolve(WeeklyBookingReminderJob.ScheduleTimeZone);

    [Fact]
    public void It_runs_on_saturday_morning()
    {
        Assert.Equal("0 10 * * 6", WeeklyBookingReminderJob.Cron);
    }

    [Theory]
    // Saturday 19 Dec 2026, 10:00 Cairo (UTC+2): the job's own time.
    [InlineData("2026-12-19T08:00:00Z")]
    // Late the same Saturday: still the week starting tomorrow.
    [InlineData("2026-12-19T21:30:00Z")]
    public void On_saturday_the_coming_week_is_sunday_to_saturday(string now)
    {
        var (start, end, first) = WeeklyBookingReminderJob.ComingWeek(
            DateTime.Parse(now, null, System.Globalization.DateTimeStyles.AdjustToUniversal), Cairo);

        Assert.Equal(new DateOnly(2026, 12, 20), first);
        Assert.Equal(DayOfWeek.Sunday, first.DayOfWeek);
        // Sunday 00:00 Cairo to the next Sunday 00:00 Cairo.
        Assert.Equal(new DateTime(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc), start);
        Assert.Equal(new DateTime(2026, 12, 26, 22, 0, 0, DateTimeKind.Utc), end);
    }
}
