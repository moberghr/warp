using System.Net;
using Microsoft.AspNetCore.Http;

namespace Warp.Dashboard;

/// <summary>
/// What "local" means to the dashboard: a loopback connection, addressed by a loopback host name. Shared by
/// <c>RequireLocalRequests()</c> and the host-name check on dashboards mapped without an authorization policy.
/// </summary>
internal static class WarpLoopback
{
    // Header ForwardedHeadersMiddleware writes the connection's own address into when it replaces the remote
    // address with a forwarded one (ForwardedHeadersDefaults.XOriginalForHeaderName).
    private const string OriginalForHeader = "X-Original-For";

    /// <summary>
    /// Whether the request reached this machine over loopback. A null remote address (a non-TCP transport)
    /// fails closed. When forwarded headers replaced the remote address, the connection the forwarding hop
    /// arrived on must have been loopback too, so a forwarded loopback address from another machine does not
    /// count as local.
    /// </summary>
    public static bool IsLoopbackConnection(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp == null || !IPAddress.IsLoopback(remoteIp))
        {
            return false;
        }

        if (!context.Request.Headers.TryGetValue(OriginalForHeader, out var originalFor))
        {
            return true;
        }

        return originalFor.Count == 1 && TryParseAddress(originalFor[0], out var original) && IPAddress.IsLoopback(original);
    }

    /// <summary>
    /// Whether the Host header names this machine's loopback interface: <c>localhost</c>, an address in
    /// <c>127.0.0.0/8</c> or <c>[::1]</c>, any port.
    /// </summary>
    public static bool IsLoopbackHost(HostString host)
    {
        if (!host.HasValue)
        {
            return false;
        }

        var name = host.Host;

        if (string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // HostString.Host keeps an IPv6 literal's brackets.
        var literal = name.StartsWith('[') && name.EndsWith(']') ? name[1..^1] : name;

        return IPAddress.TryParse(literal, out var address) && IPAddress.IsLoopback(address);
    }

    // The middleware writes an IPEndPoint ("1.2.3.4:5678", "[::1]:5678"), or a bare address when the port is unknown.
    private static bool TryParseAddress(string? value, out IPAddress address)
    {
        if (IPEndPoint.TryParse(value ?? string.Empty, out var endPoint))
        {
            address = endPoint.Address;

            return true;
        }

        address = IPAddress.None;

        return false;
    }
}
