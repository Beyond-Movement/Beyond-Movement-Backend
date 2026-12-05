using BeyondMovement.Api.Operations;
using BeyondMovement.Infrastructure;
using BeyondMovement.Modules.Identity.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: these tests delete the Admin.</summary>
public sealed class OperatorCommandApiFactory : ApiFactory;

/// <summary>
/// The one-off deploy commands. A deployed database gets its schema and first Admin only
/// through these, so a wrong exit code would let a broken deploy carry on.
/// </summary>
public sealed class OperatorCommandTests(OperatorCommandApiFactory factory)
    : IClassFixture<OperatorCommandApiFactory>
{
    private async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task<int> DeleteAdminsAsync() =>
        QueryAsync(db => db.Users.Where(u => u.Role == UserRole.Admin).ExecuteDeleteAsync());

    private Task<List<string>> AdminEmailsAsync() =>
        QueryAsync(db => db.Users.Where(u => u.Role == UserRole.Admin).Select(u => u.Email).ToListAsync());

    [Theory]
    [InlineData(new[] { "migrate" }, "migrate")]
    [InlineData(new[] { "seed-admin" }, "seed-admin")]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "--urls=http://+:8080" }, null)]
    [InlineData(new[] { "migrate", "seed-admin" }, null)]
    [InlineData(new[] { "Migrate" }, null)]
    public void Only_a_single_known_command_switches_the_api_into_command_mode(string[] args, string? expected) =>
        Assert.Equal(expected, OperatorCommands.Find(args));

    [Fact]
    public async Task Migrate_succeeds_on_an_up_to_date_database()
    {
        var exitCode = await OperatorCommands.RunAsync(OperatorCommands.Migrate, factory.Services);

        Assert.Equal(0, exitCode);
        Assert.Empty(await QueryAsync(db => db.Database.GetPendingMigrationsAsync()));
    }

    [Fact]
    public async Task Seed_admin_creates_the_first_admin_from_configuration()
    {
        await DeleteAdminsAsync();

        var exitCode = await OperatorCommands.RunAsync(OperatorCommands.SeedAdmin, factory.Services);

        Assert.Equal(0, exitCode);
        Assert.Equal([ApiFactory.AdminEmail], await AdminEmailsAsync());
    }

    [Fact]
    public async Task Seed_admin_is_safe_to_run_again()
    {
        await OperatorCommands.RunAsync(OperatorCommands.SeedAdmin, factory.Services);

        var exitCode = await OperatorCommands.RunAsync(OperatorCommands.SeedAdmin, factory.Services);

        Assert.Equal(0, exitCode);
        Assert.Single(await AdminEmailsAsync());
    }

    [Fact]
    public async Task Seed_admin_fails_when_there_is_no_admin_and_nothing_to_create_one_from()
    {
        await DeleteAdminsAsync();
        using var unconfigured = factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["Seed:AdminPassword"] = "" })));

        var exitCode = await OperatorCommands.RunAsync(OperatorCommands.SeedAdmin, unconfigured.Services);

        // A deliberate run that creates nobody must stop the deploy rather than pass quietly.
        Assert.Equal(1, exitCode);
        Assert.Empty(await AdminEmailsAsync());
    }
}
