using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Authentication;

namespace DebugAgents;

/// <summary>
/// Network configuration inspector — the effective defaults of the runtime's default outbound
/// HTTP client ("can a hung downstream hang this process?") and DNS resolver information with
/// a lookup-only resolution test. Read-only: nothing here opens a connection, and the
/// application's own clients are never inspected.
/// </summary>
public static class NetworkConfigInspector
{
    /// <summary>Upper bound for the DNS lookup performed by <see cref="GetDnsInfo"/>.</summary>
    internal static readonly TimeSpan DnsLookupTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Resolver file parsed on Linux/macOS; <c>DEBUG_AGENT_RESOLV_CONF</c> overrides it.</summary>
    internal static string ResolvConfPath { get; set; } = "/etc/resolv.conf";

    private static readonly string[] ProxyEnvironmentVariables =
        { "HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy" };

    /// <summary>Parsed resolver directives of a resolv.conf file.</summary>
    internal sealed record ResolverConfig(
        List<string> Nameservers,
        List<string> SearchDomains,
        Dictionary<string, object?> Options);

    [DebugTool("get_http_client_config", "Effective defaults of the runtime's default outbound HttpClient: connect and overall timeouts, connection pool limits, proxy mode, redirects and TLS minimum version, with warnings for missing timeouts. Inspects defaults only; makes no network I/O.")]
    public static object GetHttpClientConfig()
    {
        // Fresh instances carry the framework defaults; nothing is ever sent through them.
        using var sockets = new SocketsHttpHandler();
        using var redirects = new HttpClientHandler();
        using var client = new HttpClient();

        var notes = new List<string>();
        var warnings = new List<string>();

        int? connect = Milliseconds(sockets.ConnectTimeout);
        int? overall = Milliseconds(client.Timeout);
        int? idle = Milliseconds(sockets.PooledConnectionIdleTimeout);
        int? lifetime = Milliseconds(sockets.PooledConnectionLifetime);
        int? pingDelay = Milliseconds(sockets.KeepAlivePingDelay);
        // int.MaxValue is the documented "no limit" value.
        int? maxConnectionsPerHost = sockets.MaxConnectionsPerServer == int.MaxValue ? null : sockets.MaxConnectionsPerServer;
        // SocketsHttpHandler exposes neither; null = "not set". Only overall_request_timeout_ms applies.
        int? responseHeaderTimeoutMs = null;
        int? readTimeoutMs = null;

        notes.Add("Read from fresh instances of System.Net.Http.HttpClient (Timeout), SocketsHttpHandler "
            + "(connect timeout, pool, TLS) and HttpClientHandler (redirects). Named/typed clients and "
            + "IHttpClientFactory are configured per client and are not the default client.");
        notes.Add("SocketsHttpHandler has no separate TLS-handshake, response-header, read or write "
            + "timeout: only overall_request_timeout_ms (HttpClient.Timeout) bounds a call.");
        if (connect == null)
            notes.Add("connect_timeout_ms: SocketsHttpHandler.ConnectTimeout defaults to Timeout.InfiniteTimeSpan "
                + "on this runtime; the TLS handshake is bounded by it too");
        notes.Add($"Pool: PooledConnectionIdleTimeout = {Describe(idle)} (keep_alive_timeout_ms), "
            + $"PooledConnectionLifetime = {Describe(lifetime)} "
            + (lifetime == null ? "(connections are never recycled by age); " : "(connections older than this are recycled); ")
            + $"HTTP/2 keep-alive pings are {(pingDelay == null ? "off" : pingDelay + " ms")} by default");
        notes.Add(maxConnectionsPerHost == null
            ? "max_connections_per_host: MaxConnectionsPerServer = int.MaxValue, so the pool is unbounded; "
              + "there is no separate cap on idle connections"
            : "there is no separate cap on idle connections (only MaxConnectionsPerServer)");

        var tlsMinVersion = TlsVersionName(sockets.SslOptions.EnabledSslProtocols);
        notes.Add(tlsMinVersion == null
            ? "tls.min_version: SslOptions.EnabledSslProtocols = None, so the operating system's default TLS "
              + "policy applies (no managed minimum)"
            : "tls.min_version read from SocketsHttpHandler.SslOptions.EnabledSslProtocols");
        // A fresh handler validates certificates; a custom callback would make that unknowable.
        bool? insecureSkipVerify = sockets.SslOptions.RemoteCertificateValidationCallback == null ? false : null;
        if (!redirects.CheckCertificateRevocationList)
            notes.Add("Certificate revocation checking is off by default (HttpClientHandler.CheckCertificateRevocationList = false)");
        notes.Add($"Redirects: HttpClientHandler.AllowAutoRedirect = {(redirects.AllowAutoRedirect ? "true" : "false")}, "
            + $"MaxAutomaticRedirections = {redirects.MaxAutomaticRedirections}");

        var proxy = DescribeProxy(sockets.UseProxy, notes);

        if (overall == null)
            warnings.Add("No overall request timeout: a hung downstream blocks the caller until the OS gives up");
        if (connect == null)
            warnings.Add("No connect timeout");
        if (responseHeaderTimeoutMs == null && readTimeoutMs == null)
            warnings.Add("No response timeout: a server that accepts the connection and never answers hangs the call");
        if (insecureSkipVerify == true)
            warnings.Add("TLS certificate verification is disabled on the default client");

        return new Dictionary<string, object?>
        {
            ["platform"] = $"{RuntimeInformation.FrameworkDescription} on {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
            ["client"] = "System.Net.Http.HttpClient (default HttpClientHandler over SocketsHttpHandler)",
            ["connect_timeout_ms"] = connect,
            ["tls_handshake_timeout_ms"] = null, // no separate setting; bounded by connect_timeout_ms
            ["response_header_timeout_ms"] = responseHeaderTimeoutMs,
            ["read_timeout_ms"] = readTimeoutMs,
            ["write_timeout_ms"] = null, // no separate setting; bounded by overall_request_timeout_ms
            ["overall_request_timeout_ms"] = overall,
            ["keep_alive"] = true, // connections are pooled and reused
            ["keep_alive_timeout_ms"] = idle,
            ["max_idle_connections"] = null, // no global idle-pool cap
            ["max_idle_connections_per_host"] = null, // no idle-pool cap; bounded by max_connections_per_host
            ["max_connections_per_host"] = maxConnectionsPerHost,
            ["proxy"] = proxy,
            ["follows_redirects"] = (bool?)redirects.AllowAutoRedirect,
            ["max_redirects"] = (int?)redirects.MaxAutomaticRedirections,
            ["tls"] = new Dictionary<string, object?>
            {
                ["min_version"] = tlsMinVersion,
                ["insecure_skip_verify"] = insecureSkipVerify,
            },
            ["notes"] = notes,
            ["warnings"] = warnings,
        };
    }

    /// <summary>Infinite (and any negative) TimeSpan means "no timeout".</summary>
    private static int? Milliseconds(TimeSpan timeout) =>
        timeout < TimeSpan.Zero ? null : (int?)Math.Round(timeout.TotalMilliseconds);

    private static string Describe(int? ms) => ms == null ? "none" : ms + " ms";

    // Lowest enabled protocol wins. SslProtocols.Tls (0xC0) and Tls11 (0x300) are obsolete
    // (SYSLIB0039), so they are compared by their numeric values.
    private static string? TlsVersionName(SslProtocols protocols)
    {
        var flags = (int)protocols;
        if ((flags & 0x00C0) != 0) return "TLS1.0";
        if ((flags & 0x0300) != 0) return "TLS1.1";
        if (protocols.HasFlag(SslProtocols.Tls12)) return "TLS1.2";
        if (protocols.HasFlag(SslProtocols.Tls13)) return "TLS1.3";
        return null;
    }

    /// <summary>
    /// The proxy the default handler would use: HttpClient.DefaultProxy, which .NET builds from
    /// HTTP_PROXY/HTTPS_PROXY/ALL_PROXY/NO_PROXY when any is set and from the operating system's
    /// proxy settings otherwise. Probed with IsBypassed/GetProxy, never with a request.
    /// </summary>
    private static Dictionary<string, object?> DescribeProxy(bool useProxy, List<string> notes)
    {
        string mode = "none";
        string? http = null, https = null, noProxy = null;

        if (useProxy)
        {
            var fromEnvironment = ProxyEnvironmentVariables.Any(v => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)));
            var proxy = HttpClient.DefaultProxy;
            http = ProxyFor(proxy, "http");
            https = ProxyFor(proxy, "https");
            if (http != null || https != null)
            {
                mode = fromEnvironment ? "env" : "fixed";
                if (fromEnvironment)
                    noProxy = Environment.GetEnvironmentVariable("NO_PROXY") ?? Environment.GetEnvironmentVariable("no_proxy");
            }
            notes.Add("proxy: SocketsHttpHandler.UseProxy = true, so HttpClient.DefaultProxy applies "
                + "(built from HTTP_PROXY/HTTPS_PROXY/ALL_PROXY/NO_PROXY when any is set, otherwise from the "
                + "operating system's proxy settings; \"fixed\" = configured outside the environment)");
        }
        else
        {
            notes.Add("proxy: SocketsHttpHandler.UseProxy = false, so no proxy is used");
        }

        return new Dictionary<string, object?>
        {
            ["mode"] = mode,
            ["http"] = http,
            ["https"] = https,
            ["no_proxy"] = noProxy,
        };
    }

    private static string? ProxyFor(IWebProxy? proxy, string scheme)
    {
        if (proxy == null) return null;
        try
        {
            var target = new Uri($"{scheme}://example.com/");
            if (proxy.IsBypassed(target)) return null;
            var resolved = proxy.GetProxy(target)?.ToString();
            return resolved == null ? null : SecretMasker.RedactString(resolved);
        }
        catch
        {
            return null;
        }
    }

    [DebugTool("get_dns_info", "DNS resolver info (nameservers, search domains and options from resolv.conf) plus a lookup-only resolution of a hostname (default localhost); no connection is made. Reports resolution time and slow-resolution warnings.")]
    public static async Task<object> GetDnsInfo(
        [ToolParam("Hostname to resolve (default: localhost)", Required = false)] string hostname = "localhost")
    {
        hostname = string.IsNullOrWhiteSpace(hostname) ? "localhost" : hostname.Trim();

        var notes = new List<string>();
        var warnings = new List<string>();

        // Lookup only: no socket is opened and nothing is sent to the resolved addresses.
        string[]? resolvedIps = null;
        string? error = null;
        var sw = Stopwatch.StartNew();
        try
        {
            var lookup = Dns.GetHostAddressesAsync(hostname);
            using var timeoutCts = new CancellationTokenSource(DnsLookupTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
            var completed = await Task.WhenAny(lookup, Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token)).ConfigureAwait(false);
            if (completed != lookup)
            {
                error = timeoutCts.IsCancellationRequested
                    ? $"DNS resolution of '{hostname}' timed out after {DnsLookupTimeout.TotalSeconds:0} s"
                    : $"DNS resolution of '{hostname}' was cancelled";
                // The abandoned lookup may still fault later; observe it so it never surfaces as unobserved.
                _ = lookup.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            else
            {
                var addresses = await lookup.ConfigureAwait(false);
                resolvedIps = addresses.Select(a => a.ToString()).ToArray();
            }
        }
        catch (Exception ex)
        {
            error = $"DNS resolution of '{hostname}' failed: {ex.Message}";
        }
        finally
        {
            sw.Stop();
        }

        double resolutionMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        List<string>? nameservers = null;
        List<string>? searchDomains = null;
        Dictionary<string, object?>? resolverOptions = null;
        string? resolverConfigPath = null;

        if (OperatingSystem.IsWindows())
        {
            notes.Add("Windows has no resolv.conf: the resolver is configured per network adapter and is not introspected here");
        }
        else
        {
            resolverConfigPath = Environment.GetEnvironmentVariable("DEBUG_AGENT_RESOLV_CONF");
            if (string.IsNullOrWhiteSpace(resolverConfigPath)) resolverConfigPath = ResolvConfPath;

            try
            {
                var config = ParseResolvConf(File.ReadAllText(resolverConfigPath));
                nameservers = config.Nameservers;
                searchDomains = config.SearchDomains;
                resolverOptions = config.Options;

                if (OperatingSystem.IsMacOS())
                    notes.Add("macOS resolves through the system resolver, not resolv.conf; the file only mirrors the primary resolver");

                if (config.Options.TryGetValue("ndots", out var ndotsValue) && ndotsValue is int ndots
                    && ndots >= 3 && config.SearchDomains.Count >= 2)
                {
                    warnings.Add($"ndots={ndots} with {config.SearchDomains.Count} search domains: every external name "
                        + "may cost several lookups (typical in Kubernetes); consider FQDNs or a smaller ndots");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"resolver config {resolverConfigPath} could not be read; nameservers and search domains are unknown");
            }
        }

        if (sw.Elapsed.TotalMilliseconds > 500)
            warnings.Add($"DNS resolution took {sw.Elapsed.TotalMilliseconds:0} ms - slow name resolution adds latency "
                + "to every new connection");

        return new Dictionary<string, object?>
        {
            ["hostname"] = hostname,
            ["resolved_ips"] = resolvedIps,
            ["resolution_time_ms"] = resolutionMs,
            ["resolution_time"] = HumanDuration(sw.Elapsed),
            ["nameservers"] = nameservers,
            ["search_domains"] = searchDomains,
            ["resolver_options"] = resolverOptions,
            ["resolver_config_path"] = resolverConfigPath,
            ["error"] = error,
            ["warnings"] = warnings,
            ["notes"] = notes,
        };
    }

    private static string HumanDuration(TimeSpan elapsed) => elapsed.TotalSeconds >= 1
        ? $"{elapsed.TotalSeconds:F2} s"
        : $"{elapsed.TotalMilliseconds:F2} ms";

    /// <summary>
    /// Parses the nameserver, search, domain and options directives of a resolv.conf file.
    /// A <c>#</c> or <c;</c> starts a comment; other directives are ignored. Numeric option
    /// values (<c>ndots:5</c>) are returned as ints, flag options (<c>rotate</c>) as true.
    /// </summary>
    internal static ResolverConfig ParseResolvConf(string content)
    {
        var nameservers = new List<string>();
        var search = new List<string>();
        var options = new Dictionary<string, object?>(StringComparer.Ordinal);
        string? domain = null;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine;
            var comment = line.IndexOfAny(new[] { '#', ';' });
            if (comment >= 0) line = line[..comment];

            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0) continue;

            switch (fields[0])
            {
                case "nameserver" when fields.Length > 1:
                    if (!nameservers.Contains(fields[1])) nameservers.Add(fields[1]);
                    break;
                case "search":
                    foreach (var d in fields.Skip(1))
                        if (!search.Contains(d)) search.Add(d);
                    break;
                case "domain" when fields.Length > 1:
                    domain = fields[1];
                    break;
                case "options":
                    foreach (var option in fields.Skip(1))
                    {
                        var separator = option.IndexOf(':');
                        if (separator < 0)
                        {
                            options[option] = true;
                            continue;
                        }
                        var value = option[(separator + 1)..];
                        options[option[..separator]] = int.TryParse(value, out var number) ? number : value;
                    }
                    break;
            }
        }

        // `domain` is the older single-entry form of `search`.
        if (search.Count == 0 && domain != null) search.Add(domain);

        return new ResolverConfig(nameservers, search, options);
    }
}
