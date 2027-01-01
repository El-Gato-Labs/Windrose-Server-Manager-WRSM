using System.Net;
using Microsoft.AspNetCore.Hosting;
using WRSM.Server.Config;

namespace WRSM.Server.Security;

/// <summary>
/// Keeps WRSM's listening sockets on the loopback interface. Kestrel endpoints can come from several places
/// besides the code that starts the host: appsettings, Kestrel__Endpoints__* environment variables, the
/// ASPNETCORE_URLS / HTTP_PORTS hosting settings and PreferHostingUrls. None of them may add an endpoint, so
/// the host is configured with exactly one explicit loopback listener and the bound addresses are verified
/// again after startup.
/// </summary>
public static class LoopbackBinding
{
    public const string NotLoopbackMessage =
        "WRSM is a localhost-only admin tool. Set server.bindAddress to localhost, 127.0.0.1, or ::1.";

    /// <summary>
    /// Replaces every configuration-supplied endpoint with one explicit listener on the configured loopback
    /// address and port.
    /// </summary>
    public static void Configure(WebApplicationBuilder builder, WrsmConfig config)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);

        if (!TryParseBindAddress(config.Server.BindAddress, out var address))
        {
            throw new InvalidOperationException(NotLoopbackMessage);
        }

        var port = config.Server.Port;

        // Hosting-level settings are turned into server addresses, and PreferHostingUrls lets them override the
        // explicit listener below. Blank them so only the listener configured here can bind.
        builder.Configuration[WebHostDefaults.ServerUrlsKey] = "";
        builder.Configuration["http_ports"] = "";
        builder.Configuration["https_ports"] = "";
        builder.Configuration[WebHostDefaults.PreferHostingUrlsKey] = "false";

        builder.WebHost.ConfigureKestrel(options =>
        {
            // The Kestrel configuration section is loaded from every configuration source. Dropping the loader
            // discards the endpoints it would have added.
            options.ConfigurationLoader = null;
            if (address is null)
            {
                options.ListenLocalhost(port);
            }
            else
            {
                options.Listen(address, port);
            }
        });
    }

    /// <summary>
    /// Returns the addresses the server reports that are not on the loopback interface. An address that cannot
    /// be parsed (a wildcard, a Unix socket, a named pipe) is treated as non-loopback.
    /// </summary>
    public static IReadOnlyList<string> FindNonLoopbackAddresses(IEnumerable<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        return addresses.Where(address => !IsLoopbackAddress(address)).ToArray();
    }

    public static bool IsLoopbackAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) ||
            !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        return uri.HostNameType switch
        {
            UriHostNameType.Dns => uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase),
            UriHostNameType.IPv4 or UriHostNameType.IPv6 =>
                IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip),
            _ => false
        };
    }

    /// <summary>
    /// Parses server.bindAddress. A null <paramref name="address"/> with a true result means "localhost", which
    /// is bound on both loopback families by Kestrel.
    /// </summary>
    public static bool TryParseBindAddress(string? bindAddress, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(bindAddress))
        {
            return false;
        }

        var host = bindAddress.Trim();
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var parsed) && IPAddress.IsLoopback(parsed))
        {
            address = parsed;
            return true;
        }

        return false;
    }
}
