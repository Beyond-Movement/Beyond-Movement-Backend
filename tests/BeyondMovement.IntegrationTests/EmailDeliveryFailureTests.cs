using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// What callers see when the email provider is down. Forgot Password must look exactly like a
/// successful request, or it reveals which addresses have accounts; an invitation must say the
/// email failed, so the Admin knows to try again rather than wait for an athlete who never hears.
/// </summary>
public sealed class EmailDeliveryFailureTests(ApiFactory factory) : IClassFixture<ApiFactory>, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record AuthPayload(string AccessToken);

    private TestEmailOutbox Outbox => factory.Services.GetRequiredService<TestEmailOutbox>();

    public void Dispose() => Outbox.Failing = false;

    private async Task<HttpClient> AdminClientAsync()
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthPayload>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("errorCode", out var code)
            ? code.GetString()
            : null;

    [Fact]
    public async Task Forgot_password_answers_the_same_for_a_real_account_when_the_email_fails()
    {
        var client = factory.CreateClient();
        Outbox.Failing = true;

        var known = await client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = ApiFactory.AdminEmail });
        var unknown = await client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email = "nobody@nowhere.test" });

        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(unknown.StatusCode, known.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await known.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_invitation_whose_email_fails_says_so_and_sending_again_recovers()
    {
        var admin = await AdminClientAsync();
        const string email = "unlucky.athlete@example.test";

        Outbox.Failing = true;
        var failed = await admin.PostAsJsonAsync("/api/v1/invitations", new { email });

        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal("INVITATION_EMAIL_FAILED", await ErrorCodeAsync(failed));

        Outbox.Failing = false;
        var retried = await admin.PostAsJsonAsync("/api/v1/invitations", new { email });

        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Single(Outbox.Messages, m => m.To == email);

        // The retry replaced the first, never-delivered code rather than adding a second invitation.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Invitations.CountAsync(i => i.Email == email && i.Status == InvitationStatus.Pending));
    }

    [Fact]
    public async Task A_resend_whose_email_fails_says_so()
    {
        var admin = await AdminClientAsync();
        var created = await admin.PostAsJsonAsync("/api/v1/invitations", new { email = "resend.athlete@example.test" });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Outbox.Failing = true;
        var resend = await admin.PostAsync($"/api/v1/invitations/{id}/resend", null);

        Assert.Equal(HttpStatusCode.BadGateway, resend.StatusCode);
        Assert.Equal("INVITATION_EMAIL_FAILED", await ErrorCodeAsync(resend));
    }
}

/// <summary>
/// Outside Development the console fallback would write invitation codes and reset links into the
/// logs. A deployment with no email transport must refuse to start instead.
/// </summary>
public sealed class EmailTransportRequiredTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static string Flatten(Exception error) =>
        error is AggregateException aggregate
            ? string.Join(" | ", aggregate.Flatten().InnerExceptions.Select(x => x.Message))
            : error.InnerException is null ? error.Message : $"{error.Message} | {Flatten(error.InnerException)}";

    [Fact]
    public void Production_without_an_email_transport_refuses_to_start()
    {
        using var production = factory.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Smtp:Host"] = "",
                ["Email:Postmark:ServerToken"] = ""
            }));
        });

        var error = Record.Exception(() => production.CreateClient());

        Assert.NotNull(error);
        Assert.Contains("No email transport is configured", Flatten(error));
    }

    [Fact]
    public async Task Production_with_an_smtp_transport_starts()
    {
        using var production = factory.WithWebHostBuilder(b => b.UseEnvironment("Production"));

        var health = await production.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }
}
