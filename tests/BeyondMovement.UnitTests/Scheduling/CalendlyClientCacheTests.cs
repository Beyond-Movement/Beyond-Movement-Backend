using System.Net;
using System.Text;
using BeyondMovement.Infrastructure.Calendly;
using BeyondMovement.Modules.Scheduling.Calendly;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BeyondMovement.UnitTests.Scheduling;

/// <summary>
/// Event types are asked of Calendly once and then reused, so the Book screen and a booking do
/// not each wait on a round trip for something that only changes when the coach edits Calendly.
/// </summary>
public class CalendlyClientCacheTests
{
    private const string TypeUri = "https://api.calendly.com/event_types/abc";

    private sealed class CountingHandler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            const string body = """
                {"resource":{"uri":"https://api.calendly.com/event_types/abc","name":"Online","duration":60,
                "active":true,"scheduling_url":"https://calendly.com/x","locations":[]}}
                """;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK ? body : """{"message":"nope"}""",
                    Encoding.UTF8, "application/json")
            });
        }
    }

    private static CalendlyClient Client(CountingHandler handler, IMemoryCache cache) => new(
        new HttpClient(handler) { BaseAddress = new Uri("https://api.calendly.com") },
        Options.Create(new CalendlyOptions { ApiToken = "token" }), cache, NullLogger<CalendlyClient>.Instance);

    [Fact]
    public async Task An_event_type_is_fetched_once_and_then_reused()
    {
        var handler = new CountingHandler();
        var cache = new MemoryCache(new MemoryCacheOptions());

        var first = await Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None);
        var second = await Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None);

        Assert.Equal(60, second.DurationMinutes);
        Assert.Equal(first, second);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task After_forgetting_the_event_types_the_next_read_asks_Calendly_again()
    {
        var handler = new CountingHandler();
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None);

        Client(handler, cache).ForgetEventTypes();
        await Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None);
        await Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None);

        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_failure_is_not_remembered()
    {
        var handler = new CountingHandler(HttpStatusCode.ServiceUnavailable);
        var cache = new MemoryCache(new MemoryCacheOptions());

        await Assert.ThrowsAsync<CalendlyApiException>(() =>
            Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None));
        await Assert.ThrowsAsync<CalendlyApiException>(() =>
            Client(handler, cache).GetEventTypeAsync(TypeUri, CancellationToken.None));

        Assert.Equal(2, handler.Calls);
    }
}
