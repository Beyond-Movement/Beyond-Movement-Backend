using Microsoft.AspNetCore.HttpOverrides;

namespace BeyondMovement.Api;

/// <summary>
/// Recovers the caller's real IP address behind the API gateway (the <c>ForwardedHeaders</c>
/// configuration section).
/// <para>
/// In production every request reaches Kestrel from API Gateway's VPC link, so without this
/// <c>Connection.RemoteIpAddress</c> is the gateway's own address for everyone, and the per-IP
/// rate limits (invitation validation, password reset) would be shared by every user at once.
/// The gateway appends the caller's address to <c>X-Forwarded-For</c>; this takes it from there.
/// </para>
/// <para>
/// <b>Trust is limited to the networks listed.</b> Anyone can send an <c>X-Forwarded-For</c>
/// header, so it is honoured only on a connection that comes from one of
/// <see cref="ClientAddressOptions.KnownNetworks"/> - the gateway's subnets - and only its last
/// entry, the one the gateway itself added, is used. With nothing configured, only loopback is
/// trusted (ASP.NET Core's default), which is right for local development and tests.
/// </para>
/// </summary>
public sealed class ClientAddressOptions
{
    public const string SectionName = "ForwardedHeaders";

    /// <summary>
    /// CIDR ranges the gateway connects from, e.g. <c>10.0.128.0/20</c>
    /// (<c>ForwardedHeaders__KnownNetworks__0</c>). Checked at startup.
    /// </summary>
    public string[] KnownNetworks { get; set; } = [];

    public static bool IsValidNetwork(string value) => System.Net.IPNetwork.TryParse(value, out _);
}

public static class ClientAddress
{
    public static IServiceCollection AddClientAddress(this IServiceCollection services)
    {
        services.AddOptions<ClientAddressOptions>()
            .BindConfiguration(ClientAddressOptions.SectionName)
            .Validate(o => o.KnownNetworks.All(ClientAddressOptions.IsValidNetwork),
                "ForwardedHeaders:KnownNetworks must hold CIDR ranges such as 10.0.128.0/20.")
            .ValidateOnStart();

        // Resolved from options rather than read here, so configuration added after the host
        // is built (as the integration tests do) still applies.
        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<Microsoft.Extensions.Options.IOptions<ClientAddressOptions>>((forwarded, client) =>
            {
                forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

                // Only the hop the gateway added; anything earlier in the header came from the
                // caller and proves nothing.
                forwarded.ForwardLimit = 1;

                var networks = client.Value.KnownNetworks;
                if (networks.Length == 0)
                    return;   // keep the loopback-only defaults

                // Clearing matters: the defaults trust loopback, and an empty list would mean
                // trusting every sender.
                forwarded.KnownIPNetworks.Clear();
                forwarded.KnownProxies.Clear();
                foreach (var network in networks)
                    forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
            });

        return services;
    }
}
