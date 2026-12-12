using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace DebugAgents;

/// <summary>
/// Pre-parsed set of explicitly trusted reverse proxy IP addresses and CIDR networks
/// configured via <c>DEBUG_AGENT_TRUSTED_PROXIES</c> / <c>DebugAgent:TrustedProxies</c>.
/// </summary>
public sealed class TrustedProxyList
{
    private readonly IReadOnlyList<IPNetwork> _networks;

    /// <summary>An empty allowlist (only loopback and private-network peers are trusted).</summary>
    public static TrustedProxyList Empty { get; } = new(Array.Empty<IPNetwork>());

    private TrustedProxyList(IReadOnlyList<IPNetwork> networks) => _networks = networks;

    /// <summary>Number of valid addresses/CIDRs parsed into this list.</summary>
    public int Count => _networks.Count;

    /// <summary>
    /// Parses a comma- or semicolon-separated list of IP addresses and CIDR networks.
    /// Invalid or blank entries are ignored.
    /// </summary>
    public static TrustedProxyList Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return Empty;

        var networks = new List<IPNetwork>();
        foreach (var raw in spec.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseNetwork(raw, out var network))
                networks.Add(network);
        }

        return networks.Count == 0 ? Empty : new TrustedProxyList(networks);
    }

    /// <summary>Reports whether <paramref name="address"/> belongs to any entry in this list.</summary>
    public bool Contains(IPAddress? address)
    {
        if (address == null || _networks.Count == 0) return false;
        var normalized = ClientIpResolver.NormalizeAddress(address);
        foreach (var net in _networks)
        {
            if (net.BaseAddress.AddressFamily == normalized.AddressFamily && net.Contains(normalized))
                return true;
        }
        return false;
    }

    private static bool TryParseNetwork(string raw, out IPNetwork network)
    {
        network = default;
        var s = raw.Trim();
        if (s.Length == 0) return false;

        var slash = s.IndexOf('/');
        if (slash < 0)
        {
            if (!ClientIpResolver.TryParseIp(s, out var single)) return false;
            var prefixLen = single.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            network = new IPNetwork(single, prefixLen);
            return true;
        }

        var addrPart = s[..slash].Trim();
        var prefixPart = s[(slash + 1)..].Trim();
        if (!ClientIpResolver.TryParseIp(addrPart, out var baseIp)) return false;

        var maxBits = baseIp.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (!int.TryParse(prefixPart, out var prefix) || prefix < 0 || prefix > maxBits)
            return false;

        // Mask off any host bits so inputs like "203.0.113.10/24" normalize to "203.0.113.0/24".
        var bytes = baseIp.GetAddressBytes();
        var fullBytes = prefix / 8;
        var remBits = prefix % 8;
        if (fullBytes < bytes.Length)
        {
            if (remBits > 0)
            {
                var mask = (byte)(0xFF << (8 - remBits));
                bytes[fullBytes] = (byte)(bytes[fullBytes] & mask);
                fullBytes++;
            }
            for (var i = fullBytes; i < bytes.Length; i++)
                bytes[i] = 0;
        }

        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }
}

/// <summary>
/// Resolves the effective client IP address for agent endpoints and rate limiting.
/// Only honours <c>X-Forwarded-For</c> when the direct peer is a trusted proxy
/// (loopback, private network, or an explicit entry in <see cref="TrustedProxyList"/>),
/// walking right-to-left to defeat client-spoofed left-side entries.
/// </summary>
public static class ClientIpResolver
{
    /// <summary>Environment variable name for extra trusted reverse proxies (comma- or semicolon-separated IPs/CIDRs).</summary>
    public const string TrustedProxiesEnv = "DEBUG_AGENT_TRUSTED_PROXIES";

    /// <summary>
    /// Resolves the effective client IP address from an ASP.NET Core <paramref name="request"/>.
    /// </summary>
    /// <param name="request">The incoming HTTP request.</param>
    /// <param name="trustedProxies">Optional pre-parsed allowlist of additional trusted proxy IPs/CIDRs.</param>
    /// <returns>The normalized client IP address string, or empty string if the direct peer is unavailable.</returns>
    public static string Resolve(HttpRequest request, TrustedProxyList? trustedProxies = null) =>
        Resolve(request.HttpContext.Connection.RemoteIpAddress, request.Headers, trustedProxies);

    /// <summary>
    /// Resolves the effective client IP address from the direct peer <paramref name="remoteIpAddress"/>
    /// and request <paramref name="headers"/>.
    /// <list type="number">
    /// <item>Loopback (<c>127.0.0.0/8</c>, <c>::1</c>), private networks (<c>10.0.0.0/8</c>,
    /// <c>172.16.0.0/12</c>, <c>192.168.0.0/16</c>, <c>fc00::/7</c>, <c>fe80::/10</c>), and entries in
    /// <paramref name="trustedProxies"/> are treated as trusted proxies.</item>
    /// <item>When the direct peer is not trusted, all forwarding headers are ignored and the peer address is returned.</item>
    /// <item>When the direct peer is trusted, only <c>X-Forwarded-For</c> is inspected (other headers such as
    /// <c>X-Real-IP</c> or <c>CF-Connecting-IP</c> are ignored). Hops are walked right-to-left, skipping trusted
    /// proxies; the first untrusted hop is returned. Walking stops at the first invalid entry, returning the
    /// last valid hop seen (or the peer address if none).</item>
    /// </list>
    /// </summary>
    /// <param name="remoteIpAddress">Direct TCP peer address (<see cref="ConnectionInfo.RemoteIpAddress"/>).</param>
    /// <param name="headers">Incoming HTTP request headers.</param>
    /// <param name="trustedProxies">Optional pre-parsed allowlist of additional trusted proxy IPs/CIDRs.</param>
    /// <returns>The normalized client IP address string, or empty string if <paramref name="remoteIpAddress"/> is null.</returns>
    public static string Resolve(
        IPAddress? remoteIpAddress,
        IHeaderDictionary? headers,
        TrustedProxyList? trustedProxies = null)
    {
        if (remoteIpAddress == null) return "";

        var peer = NormalizeAddress(remoteIpAddress);
        if (!IsTrustedProxy(peer, trustedProxies) || headers == null)
            return peer.ToString();

        if (!headers.TryGetValue("X-Forwarded-For", out var headerValues) || headerValues.Count == 0)
            return peer.ToString();

        var hops = new List<string>();
        foreach (var header in headerValues)
        {
            if (string.IsNullOrEmpty(header)) continue;
            foreach (var part in header.Split(','))
                hops.Add(part);
        }

        if (hops.Count == 0)
            return peer.ToString();

        IPAddress? lastValid = null;
        for (var i = hops.Count - 1; i >= 0; i--)
        {
            if (!TryParseIp(hops[i], out var hopIp))
                break;

            lastValid = hopIp;
            if (!IsTrustedProxy(hopIp, trustedProxies))
                return hopIp.ToString();
        }

        return (lastValid ?? peer).ToString();
    }

    /// <summary>
    /// Reports whether <paramref name="address"/> is trusted as a proxy: loopback, RFC 1918/4193/4291
    /// private/link-local address, or matched by <paramref name="trustedProxies"/>.
    /// </summary>
    public static bool IsTrustedProxy(IPAddress? address, TrustedProxyList? trustedProxies = null)
    {
        if (address == null) return false;
        var ip = NormalizeAddress(address);
        if (IsDefaultTrusted(ip)) return true;
        return trustedProxies?.Contains(ip) == true;
    }

    private static bool IsDefaultTrusted(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // 127.0.0.0/8 (loopback)
            if (b[0] == 127) return true;
            // 10.0.0.0/8
            if (b[0] == 10) return true;
            // 172.16.0.0/12
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168) return true;
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip)) return true; // ::1
            var b = ip.GetAddressBytes();
            // fc00::/7 (unique local)
            if ((b[0] & 0xFE) == 0xFC) return true;
            // fe80::/10 (link-local)
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;
            return false;
        }

        return false;
    }

    internal static IPAddress NormalizeAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            return ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId != 0)
            return new IPAddress(ip.GetAddressBytes());
        return ip;
    }

    /// <summary>
    /// Parses a single IP address token, stripping optional IPv6 brackets, port, and zone ID
    /// (e.g., <c>[::1]:1234</c> -> <c>::1</c>, <c>[fe80::1%eth0]:8080</c> -> <c>fe80::1</c>,
    /// <c>1.2.3.4:5678</c> -> <c>1.2.3.4</c>). Rejects shorthand non-quad IPv4 integers.
    /// </summary>
    internal static bool TryParseIp(string? raw, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        if (s.Length == 0) return false;

        // Bracketed IPv6: "[::1]", "[::1]:1234", "[fe80::1%eth0]:8080"
        if (s[0] == '[')
        {
            var close = s.IndexOf(']');
            if (close <= 1) return false;

            var inner = s[1..close];
            var rest = s[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':' || !ushort.TryParse(rest[1..], out _))
                    return false;
            }

            if (!StripZoneId(inner, out var hostV6)) return false;
            if (!IPAddress.TryParse(hostV6, out var parsedV6) || parsedV6.AddressFamily != AddressFamily.InterNetworkV6)
                return false;

            address = NormalizeAddress(parsedV6);
            return true;
        }

        var firstColon = s.IndexOf(':');
        var lastColon = s.LastIndexOf(':');

        // Single colon: IPv4 with port ("1.2.3.4:5678").
        if (firstColon >= 0 && firstColon == lastColon)
        {
            var hostV4 = s[..firstColon];
            var portPart = s[(firstColon + 1)..];
            if (!ushort.TryParse(portPart, out _)) return false;
            return TryParseStrictIpv4(hostV4, out address);
        }

        // No colon: IPv4 ("1.2.3.4").
        if (firstColon < 0)
            return TryParseStrictIpv4(s, out address);

        // Two or more colons: unbracketed IPv6, optional zone ID ("fe80::1%en0", "::ffff:10.0.0.1").
        if (!StripZoneId(s, out var unbracketedV6)) return false;
        if (!IPAddress.TryParse(unbracketedV6, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        address = NormalizeAddress(v6);
        return true;
    }

    private static bool StripZoneId(string input, out string host)
    {
        var pct = input.IndexOf('%');
        if (pct < 0)
        {
            host = input;
            return true;
        }

        var zone = input[(pct + 1)..];
        if (zone.Length == 0 || zone.Any(char.IsWhiteSpace) || zone.Contains('%'))
        {
            host = "";
            return false;
        }

        host = input[..pct];
        return host.Length > 0;
    }

    private static bool TryParseStrictIpv4(string s, out IPAddress address)
    {
        address = IPAddress.None;
        // Require canonical 4-octet dotted-quad so integers like "12345" or "1.2" are rejected.
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        Span<byte> octets = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
        {
            if (parts[i].Length == 0 || parts[i].Length > 3) return false;
            if (!byte.TryParse(parts[i], out octets[i])) return false;
        }

        address = new IPAddress(octets);
        return true;
    }
}
