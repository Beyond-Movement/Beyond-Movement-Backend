using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeyondMovement.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace BeyondMovement.IntegrationTests;

/// <summary>Its own database: these tests change the coach's opening balance.</summary>
public sealed class OpeningBalanceApiFactory : FinanceSummaryApiFactory;

/// <summary>The money the coach had before the app: in the All Time total only.</summary>
public sealed class OpeningBalanceTests(OpeningBalanceApiFactory factory) : IClassFixture<OpeningBalanceApiFactory>
{
    private Task<int> SetAsync(string amount, string email = ApiFactory.AdminEmail) =>
        OperatorCommands.RunAsync(OperatorCommands.SetOpeningBalance, factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpeningBalance:CoachEmail"] = email,
                ["OpeningBalance:AmountEgp"] = amount,
            }))).Services);

    private async Task<JsonElement> SummaryAsync(string period)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login",
            new { email = ApiFactory.AdminEmail, password = ApiFactory.AdminPassword });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        return await client.GetFromJsonAsync<JsonElement>($"/api/v1/finance/summary?period={period}");
    }

    [Fact]
    public async Task The_all_time_total_starts_from_the_opening_balance_and_no_other_period_does()
    {
        var allTimeBefore = await SummaryAsync("AllTime");
        var monthlyBefore = await SummaryAsync("Monthly");
        Assert.Equal(0, allTimeBefore.GetProperty("openingBalanceMinor").GetInt64());

        Assert.Equal(2, await SetAsync("21000", email: "nobody@beyondmovement.test"));
        Assert.Equal(0, await SetAsync("21000"));

        var allTime = await SummaryAsync("AllTime");
        Assert.Equal(2_100_000, allTime.GetProperty("openingBalanceMinor").GetInt64());
        Assert.Equal(allTimeBefore.GetProperty("netMinor").GetInt64() + 2_100_000, allTime.GetProperty("netMinor").GetInt64());
        Assert.Equal(allTimeBefore.GetProperty("incomeMinor").GetInt64(), allTime.GetProperty("incomeMinor").GetInt64());
        Assert.Equal(allTimeBefore.GetProperty("expensesMinor").GetInt64(), allTime.GetProperty("expensesMinor").GetInt64());

        // A month counts only what happened in it.
        Assert.Equal(monthlyBefore.ToString(), (await SummaryAsync("Monthly")).ToString());

        // Setting it again replaces it.
        Assert.Equal(0, await SetAsync("20000"));
        Assert.Equal(2_000_000, (await SummaryAsync("AllTime")).GetProperty("openingBalanceMinor").GetInt64());
    }
}
