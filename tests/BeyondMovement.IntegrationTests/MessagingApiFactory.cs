using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// Athletes for the chat and notification suites: several of the seeded Admin's, and one who
/// belongs to another coach and must stay unreachable.
/// </summary>
public sealed class MessagingApiFactory : ApiFactory
{
    public const string Casey = "casey@messaging.test";
    public const string Drew = "drew@messaging.test";
    public const string Ellis = "ellis@messaging.test";
    public const string Finley = "finley@messaging.test";
    public const string Gray = "gray@messaging.test";
    public const string Foreign = "foreign@messaging.test";

    protected override async Task InitializeCoreAsync()
    {
        await base.InitializeCoreAsync();

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Casey, "Casey Message", "Tennis", new DateOnly(2001, 1, 1));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Drew, "Drew Message", "Rowing", new DateOnly(2002, 2, 2));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Ellis, "Ellis Message", "Golf", new DateOnly(2003, 3, 3));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Finley, "Finley Message", "Swimming", new DateOnly(2004, 4, 4));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Gray, "Gray Message", "Cycling", new DateOnly(2005, 5, 5));
        await AthleteApiFactory.AddAthleteAsync(db, scope.ServiceProvider, Foreign, "Foreign Message", "Judo",
            new DateOnly(2000, 1, 1), coachId: Guid.NewGuid());

        // Sessions are booked through Calendly in production; these suites write them directly,
        // so the event type the booking code would map does not matter here.
    }

    private sealed record AuthPayload(string AccessToken);

    public async Task<HttpClient> AdminAsync() => await SignInAsync(AdminEmail, AdminPassword);

    public async Task<HttpClient> AthleteAsync(string email) => await SignInAsync(email, AthleteApiFactory.AthletePassword);

    private async Task<HttpClient> SignInAsync(string email, string password)
    {
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthPayload>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    public async Task<Guid> UserIdAsync(string email)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Users.Where(x => x.Email == email).Select(x => x.Id).SingleAsync();
    }

    public async Task<Guid> ProfileIdAsync(string email)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await (from u in db.Users join p in db.AthleteProfiles on u.Id equals p.UserId
                      where u.Email == email select p.Id).SingleAsync();
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public async Task<Guid> AdminIdAsync() => await UserIdAsync(AdminEmail);

    /// <summary>A fresh scope and context, disposed with the returned handle.</summary>
    public DbHandle Db()
    {
        var scope = Services.CreateScope();
        return new DbHandle(scope, scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public sealed record DbHandle(IServiceScope Scope, AppDbContext Context) : IDisposable
    {
        public T Get<T>() where T : notnull => Scope.ServiceProvider.GetRequiredService<T>();
        public void Dispose() => Scope.Dispose();
    }
}
