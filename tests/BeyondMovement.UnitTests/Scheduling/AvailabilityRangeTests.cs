using BeyondMovement.Modules.Scheduling;
using BeyondMovement.Modules.Scheduling.Calendly;
using BeyondMovement.Modules.Scheduling.Domain;
using BeyondMovement.Modules.Scheduling.Features;
using BeyondMovement.SharedKernel;
using Microsoft.Extensions.Options;

namespace BeyondMovement.UnitTests.Scheduling;

/// <summary>
/// Which availability windows are answered. The app fixes its window when the Book screen opens;
/// a window that has since begun must still be answered, or the screen shows an error straight
/// after a successful booking (bug sheet #11).
/// </summary>
public class AvailabilityRangeTests
{
    private const string TypeUri = "https://api.calendly.com/event_types/coaching";
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedClock : IClock
    {
        public DateTime UtcNow => Now;
    }

    private sealed class FakeCalendly : ICalendlyClient
    {
        public (DateTime From, DateTime To)? Asked { get; private set; }

        public Task<CalendlyEventType> GetEventTypeAsync(string eventTypeUri, CancellationToken ct) =>
            Task.FromResult(new CalendlyEventType(TypeUri, "Coaching", 60, true, "https://calendly.com/x", []));

        public Task<IReadOnlyList<CalendlySlot>> GetAvailableTimesAsync(string eventTypeUri, DateTime fromUtc, DateTime toUtc,
            CancellationToken ct)
        {
            Asked = (fromUtc, toUtc);
            return Task.FromResult<IReadOnlyList<CalendlySlot>>([new CalendlySlot(Now.AddHours(3), "https://calendly.com/x")]);
        }

        public Task<CalendlyAccount> GetCurrentUserAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CalendlyEventType>> GetEventTypesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<CalendlyInvitee> CreateInviteeAsync(CreateCalendlyInvitee request, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelEventAsync(string eventUri, string? reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<CalendlyInvitee>> GetScheduledInviteesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static (SchedulingService Service, FakeCalendly Calendly) Create()
    {
        var calendly = new FakeCalendly();
        var options = Options.Create(new CalendlyOptions
        {
            ApiToken = "token",
            EventTypes = [new CalendlyEventTypeMapping { Uri = TypeUri, DeliveryType = DeliveryType.Online }]
        });
        return (new SchedulingService(null!, calendly, BookingLinkCatalogue.Preloaded(options.Value), new FixedClock()), calendly);
    }

    [Theory]
    [InlineData(-2)]      // this week, asked for from its first day
    [InlineData(-0.001)]  // a window the app fixed a few seconds ago
    public async Task A_window_that_has_already_begun_is_answered_from_just_ahead_of_now(double startedDaysAgo)
    {
        var (service, calendly) = Create();
        var from = Now.AddDays(startedDaysAgo);

        var result = await service.GetAvailabilityAsync("coaching", from, from.AddDays(7), CancellationToken.None);

        Assert.True(result.IsSuccess);
        // Calendly refuses a start that is not in the future; "now" is past by the time it arrives.
        Assert.Equal(Now.Add(SchedulingService.AvailabilityLead), calendly.Asked!.Value.From);
        Assert.Equal(from.AddDays(7), calendly.Asked!.Value.To);
    }

    [Fact]
    public async Task A_future_window_is_asked_for_as_given()
    {
        var (service, calendly) = Create();
        var from = Now.AddDays(1);

        var result = await service.GetAvailabilityAsync("coaching", from, from.AddDays(7), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(from, calendly.Asked!.Value.From);
    }

    [Fact]
    public async Task A_window_ending_within_the_lead_has_no_slots_and_never_asks_Calendly()
    {
        var (service, calendly) = Create();

        var result = await service.GetAvailabilityAsync("coaching", Now.AddDays(-1), Now.AddSeconds(30), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!);
        Assert.Null(calendly.Asked);
    }

    public static TheoryData<DateTime, DateTime> Refused => new()
    {
        { Now.AddDays(-8), Now.AddDays(-1) },                     // entirely in the past
        { Now.AddDays(2), Now.AddDays(1) },                       // backwards
        { Now.AddDays(1), Now.AddDays(9) },                       // longer than 7 days
        { Now.AddDays(-3), Now.AddDays(5) },                      // already begun, but longer than 7 days
        { DateTime.SpecifyKind(Now.AddDays(1), DateTimeKind.Unspecified), Now.AddDays(2) }   // no UTC offset
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Windows_that_are_really_wrong_are_still_refused(DateTime from, DateTime to)
    {
        var (service, calendly) = Create();

        var result = await service.GetAvailabilityAsync("coaching", from, to, CancellationToken.None);

        Assert.Equal(SchedulingErrors.AvailabilityRangeInvalid, result.Error);
        Assert.Null(calendly.Asked);
    }
}
