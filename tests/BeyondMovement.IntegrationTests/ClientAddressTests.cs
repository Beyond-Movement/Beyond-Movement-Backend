using System.Net;
using BeyondMovement.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BeyondMovement.IntegrationTests;

/// <summary>
/// The caller's address behind API Gateway. The per-IP rate limits key on
/// Connection.RemoteIpAddress, so it must be the caller's, and a caller must not be able to
/// choose it.
/// </summary>
public sealed class ClientAddressTests
{
    // A VPC link subnet, as configured in production.
    private const string GatewaySubnet = "10.0.128.0/20";

    /// <summary>
    /// A minimal host with the API's registration and middleware. TestServer has no real socket,
    /// so the connecting address is set first, as the network would.
    /// </summary>
    private static async Task<string?> SeenAddressAsync(
        string connectingFrom, string? forwardedFor, params string[] knownNetworks)
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(knownNetworks
                    .Select((n, i) => new KeyValuePair<string, string?>($"ForwardedHeaders:KnownNetworks:{i}", n))))
                .ConfigureServices(s => s.AddClientAddress())
                .Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse(connectingFrom);
                        return next();
                    });
                    app.UseForwardedHeaders();
                    app.Run(context => context.Response.WriteAsync(
                        context.Connection.RemoteIpAddress?.ToString() ?? "none"));
                }))
            .StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        if (forwardedFor is not null)
            request.Headers.Add("X-Forwarded-For", forwardedFor);

        var response = await host.GetTestClient().SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Behind_the_gateway_the_callers_address_is_used()
    {
        var seen = await SeenAddressAsync("10.0.130.7", "203.0.113.9", GatewaySubnet);

        Assert.Equal("203.0.113.9", seen);
    }

    [Fact]
    public async Task Only_the_address_the_gateway_appended_counts()
    {
        // The caller sent "6.6.6.6" themselves; the gateway appended the real address after it.
        var seen = await SeenAddressAsync("10.0.130.7", "6.6.6.6, 203.0.113.9", GatewaySubnet);

        Assert.Equal("203.0.113.9", seen);
    }

    [Fact]
    public async Task A_connection_from_outside_the_gateway_cannot_choose_its_address()
    {
        var seen = await SeenAddressAsync("198.51.100.20", "203.0.113.9", GatewaySubnet);

        Assert.Equal("198.51.100.20", seen);
    }

    [Fact]
    public async Task With_nothing_configured_the_header_is_ignored()
    {
        // Local development and the test suite: no gateway, so no forwarded header is trusted.
        var seen = await SeenAddressAsync("10.0.130.7", "203.0.113.9");

        Assert.Equal("10.0.130.7", seen);
    }

    [Theory]
    [InlineData("10.0.128.0/20", true)]
    [InlineData("10.0.0.0/16", true)]
    [InlineData("10.0.128.0", false)]
    [InlineData("gateway", false)]
    public void Known_networks_must_be_cidr_ranges(string value, bool valid) =>
        Assert.Equal(valid, ClientAddressOptions.IsValidNetwork(value));
}
