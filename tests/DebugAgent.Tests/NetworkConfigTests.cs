using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// ResolvConfPath and the proxy environment variables are process-global: one non-parallel
// collection, and every test restores the defaults on disposal.
[CollectionDefinition("NetworkConfig", DisableParallelization = true)]
public sealed class NetworkConfigCollection
{
}

[Collection("NetworkConfig")]
public class NetworkConfigTests : IDisposable
{
    private static readonly string DefaultResolvConfPath = NetworkConfigInspector.ResolvConfPath;
    private static readonly string[] ProxyEnvironmentVariables =
        { "HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "NO_PROXY", "no_proxy" };

    private readonly List<string> _tempFiles = new();
    private readonly List<IDisposable> _scopes = new();

    public void Dispose()
    {
        NetworkConfigInspector.ResolvConfPath = DefaultResolvConfPath;
        foreach (var scope in _scopes) scope.Dispose();
        foreach (var file in _tempFiles)
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static readonly string[] HttpConfigKeys =
    {
        "platform", "client", "connect_timeout_ms", "tls_handshake_timeout_ms", "response_header_timeout_ms",
        "read_timeout_ms", "write_timeout_ms", "overall_request_timeout_ms", "keep_alive", "keep_alive_timeout_ms",
        "max_idle_connections", "max_idle_connections_per_host", "max_connections_per_host", "proxy",
        "follows_redirects", "max_redirects", "tls", "notes", "warnings",
    };

    private static readonly string[] DnsInfoKeys =
    {
        "hostname", "resolved_ips", "resolution_time_ms", "resolution_time", "nameservers", "search_domains",
        "resolver_options", "resolver_config_path", "error", "warnings", "notes",
    };

    private static readonly string[] ProxyKeys = { "mode", "http", "https", "no_proxy" };
    private static readonly string[] TlsKeys = { "min_version", "insecure_skip_verify" };

    // Through the production registry, exactly like the engine (Execute unwraps async tools).
    private static Task<JsonElement> ExecuteAsync(string tool, Dictionary<string, object>? args = null) => Task.Run(() =>
    {
        GlobalRegistry.Instance.DiscoverTools(typeof(DebugAgentExtensions).Assembly);
        return JsonSerializer.SerializeToElement(GlobalRegistry.Instance.Execute(tool, args ?? new Dictionary<string, object>()));
    });

    private static string? NullableString(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetString();
    private static int? NullableInt(JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetInt32();
    private static List<string> Strings(JsonElement element) => element.EnumerateArray().Select(i => i.GetString() ?? "").ToList();
    private static int? Milliseconds(TimeSpan timeout) => timeout < TimeSpan.Zero ? null : (int?)Math.Round(timeout.TotalMilliseconds);

    private string TempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "dotnet-resolv-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, content);
        _tempFiles.Add(path);
        return path;
    }

    private void ClearProxyEnvironment()
    {
        foreach (var name in ProxyEnvironmentVariables)
            _scopes.Add(new EnvironmentScope(name, null));
    }

    [Fact]
    public async Task HttpClientConfigReturnsExactlyTheContractKeys()
    {
        var result = await ExecuteAsync("get_http_client_config");

        Assert.Equal(HttpConfigKeys.OrderBy(k => k, StringComparer.Ordinal), result.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(ProxyKeys.OrderBy(k => k, StringComparer.Ordinal), result.GetProperty("proxy").EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(TlsKeys.OrderBy(k => k, StringComparer.Ordinal), result.GetProperty("tls").EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.Array, result.GetProperty("notes").ValueKind);
        Assert.Equal(JsonValueKind.Array, result.GetProperty("warnings").ValueKind);
    }

    [Fact]
    public async Task HttpClientConfigReportsTheDefaultClientDefaults()
    {
        ClearProxyEnvironment();
        var result = await ExecuteAsync("get_http_client_config");

        Assert.False(string.IsNullOrEmpty(result.GetProperty("platform").GetString()));
        Assert.Contains("HttpClient", result.GetProperty("client").GetString());

        // The values come from fresh instances of the same types the tool inspects.
        using var sockets = new SocketsHttpHandler();
        using var handler = new HttpClientHandler();
        using var client = new HttpClient();

        Assert.Equal(Milliseconds(client.Timeout), NullableInt(result.GetProperty("overall_request_timeout_ms")));
        Assert.Equal(Milliseconds(sockets.ConnectTimeout), NullableInt(result.GetProperty("connect_timeout_ms")));
        Assert.Equal(Milliseconds(sockets.PooledConnectionIdleTimeout), NullableInt(result.GetProperty("keep_alive_timeout_ms")));
        Assert.Equal(sockets.MaxConnectionsPerServer == int.MaxValue ? null : sockets.MaxConnectionsPerServer,
            NullableInt(result.GetProperty("max_connections_per_host")));
        Assert.Equal(handler.AllowAutoRedirect, result.GetProperty("follows_redirects").GetBoolean());
        Assert.Equal(handler.MaxAutomaticRedirections, result.GetProperty("max_redirects").GetInt32());
        Assert.True(result.GetProperty("keep_alive").GetBoolean());

        // Documented .NET defaults (HttpClient.Timeout 100 s, 50 redirects, 1 min idle pool).
        Assert.Equal(100_000, result.GetProperty("overall_request_timeout_ms").GetInt32());
        Assert.Equal(50, result.GetProperty("max_redirects").GetInt32());
        Assert.Equal(60_000, result.GetProperty("keep_alive_timeout_ms").GetInt32());

        // SocketsHttpHandler has no separate handshake/header/read/write timeout: reported as null.
        foreach (var key in new[] { "tls_handshake_timeout_ms", "response_header_timeout_ms", "read_timeout_ms", "write_timeout_ms", "max_idle_connections", "max_idle_connections_per_host" })
            Assert.Equal(JsonValueKind.Null, result.GetProperty(key).ValueKind);

        // Certificate validation is on by default; the OS default TLS policy applies.
        var tls = result.GetProperty("tls");
        Assert.False(tls.GetProperty("insecure_skip_verify").GetBoolean());
        Assert.Equal(sockets.SslOptions.EnabledSslProtocols == System.Security.Authentication.SslProtocols.None,
            tls.GetProperty("min_version").ValueKind == JsonValueKind.Null);

        // Exact warning triggers from the contract.
        var warnings = Strings(result.GetProperty("warnings"));
        Assert.Contains(warnings, w => w == "No response timeout: a server that accepts the connection and never answers hangs the call");
        Assert.DoesNotContain(warnings, w => w.StartsWith("No overall request timeout"));
        Assert.Equal(sockets.ConnectTimeout < TimeSpan.Zero, warnings.Contains("No connect timeout"));
        Assert.Equal(tls.GetProperty("insecure_skip_verify").GetBoolean(),
            warnings.Contains("TLS certificate verification is disabled on the default client"));
        Assert.Equal(sockets.ConnectTimeout < TimeSpan.Zero,
            Strings(result.GetProperty("notes")).Any(n => n.Contains("ConnectTimeout")));

        // An unbounded pool is a note, never a warning.
        Assert.Equal(JsonValueKind.Null, result.GetProperty("max_connections_per_host").ValueKind);
        Assert.Contains(Strings(result.GetProperty("notes")), n => n.Contains("unbounded"));
        Assert.DoesNotContain(warnings, w => w.Contains("unbounded"));
    }

    [Fact]
    public async Task HttpClientConfigReportsAProxyOnlyWhenOneIsConfigured()
    {
        ClearProxyEnvironment();
        var proxy = (await ExecuteAsync("get_http_client_config")).GetProperty("proxy");

        // HttpClient.DefaultProxy: the environment variables above, else the OS proxy settings.
        var mode = proxy.GetProperty("mode").GetString()!;
        Assert.Contains(mode, new[] { "env", "none", "fixed", "unknown" });
        Assert.NotEqual("env", mode); // the environment variables are cleared

        var hasAddress = NullableString(proxy.GetProperty("http")) != null || NullableString(proxy.GetProperty("https")) != null;
        Assert.Equal(mode != "none", hasAddress);
        foreach (var key in ProxyKeys)
            Assert.True(proxy.TryGetProperty(key, out _), $"proxy.{key} is missing");
    }

    [Fact]
    public async Task DnsInfoResolvesLocalhostAndReportsTheResolverConfig()
    {
        _scopes.Add(new EnvironmentScope("DEBUG_AGENT_RESOLV_CONF", null));
        var result = await ExecuteAsync("get_dns_info");

        Assert.Equal(DnsInfoKeys.OrderBy(k => k, StringComparer.Ordinal), result.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("localhost", result.GetProperty("hostname").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
        Assert.Contains(Strings(result.GetProperty("resolved_ips")), ip => ip == "127.0.0.1" || ip == "::1");

        var milliseconds = result.GetProperty("resolution_time_ms").GetDouble();
        Assert.InRange(milliseconds, 0, NetworkConfigInspector.DnsLookupTimeout.TotalMilliseconds);
        Assert.False(string.IsNullOrEmpty(result.GetProperty("resolution_time").GetString()));
        Assert.Equal(milliseconds > 500, Strings(result.GetProperty("warnings")).Any(w => w.Contains("slow name resolution")));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(JsonValueKind.Null, result.GetProperty("resolver_config_path").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("nameservers").ValueKind);
            Assert.Contains(Strings(result.GetProperty("notes")), n => n.Contains("resolv.conf"));
        }
        else
        {
            Assert.Equal(NetworkConfigInspector.ResolvConfPath, result.GetProperty("resolver_config_path").GetString());
            Assert.Equal(JsonValueKind.Array, result.GetProperty("nameservers").ValueKind);
            Assert.Equal(JsonValueKind.Array, result.GetProperty("search_domains").ValueKind);
            Assert.Equal(JsonValueKind.Object, result.GetProperty("resolver_options").ValueKind);
        }
    }

    [Fact]
    public async Task DnsInfoParsesResolvConfAndWarnsAboutKubernetesStyleSearch()
    {
        if (OperatingSystem.IsWindows()) return; // resolv.conf is not consulted on Windows

        var path = TempFile("# Kubernetes style resolver\n"
            + "nameserver 10.96.0.10\n"
            + "nameserver 10.96.0.10          ; duplicate on purpose\n"
            + "search ns.svc.cluster.local svc.cluster.local cluster.local\n"
            + "options ndots:5 timeout:2 attempts:2 rotate\n");
        NetworkConfigInspector.ResolvConfPath = path;

        var result = await ExecuteAsync("get_dns_info", new Dictionary<string, object> { ["hostname"] = "localhost" });

        Assert.Equal(path, result.GetProperty("resolver_config_path").GetString());
        Assert.Equal(new[] { "10.96.0.10" }, Strings(result.GetProperty("nameservers")));
        Assert.Equal(new[] { "ns.svc.cluster.local", "svc.cluster.local", "cluster.local" }, Strings(result.GetProperty("search_domains")));
        var options = result.GetProperty("resolver_options");
        Assert.Equal(5, options.GetProperty("ndots").GetInt32());
        Assert.Equal(2, options.GetProperty("timeout").GetInt32());
        Assert.Equal(2, options.GetProperty("attempts").GetInt32());
        Assert.True(options.GetProperty("rotate").GetBoolean());
        Assert.Contains(Strings(result.GetProperty("warnings")), w => w ==
            "ndots=5 with 3 search domains: every external name may cost several lookups (typical in Kubernetes); consider FQDNs or a smaller ndots");
    }

    [Fact]
    public async Task DnsInfoReportsAMissingResolverFileInsteadOfFailing()
    {
        if (OperatingSystem.IsWindows()) return;

        NetworkConfigInspector.ResolvConfPath = Path.Combine(Path.GetTempPath(), "dotnet-resolv-" + Guid.NewGuid().ToString("N"));

        var result = await ExecuteAsync("get_dns_info");

        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("nameservers").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("resolver_options").ValueKind);
        Assert.Contains(Strings(result.GetProperty("notes")), n => n.Contains("could not be read"));
    }

    [Fact]
    public void ParseResolvConfHandlesDomainCommentsAndFlagOptions()
    {
        var config = NetworkConfigInspector.ParseResolvConf(
            "domain corp.example\n"
            + "; a comment line\n"
            + "nameserver 2001:db8::1\n"
            + "nameserver\t192.0.2.1   # inline comment\n"
            + "options single-request no-ldps ndots:1\n"
            + "sortlist 10.0.0.0/8\n");

        Assert.Equal(new[] { "2001:db8::1", "192.0.2.1" }, config.Nameservers);
        Assert.Equal(new[] { "corp.example" }, config.SearchDomains);
        Assert.Equal(new Dictionary<string, object?>
        {
            ["single-request"] = true,
            ["no-ldps"] = true,
            ["ndots"] = 1,
        }, config.Options);
    }

    [Fact]
    public void ParseResolvConfReturnsEmptyCollectionsForAnEmptyFile()
    {
        var config = NetworkConfigInspector.ParseResolvConf("# nothing configured\n\n   \n");

        Assert.Empty(config.Nameservers);
        Assert.Empty(config.SearchDomains);
        Assert.Empty(config.Options);
    }

    [Fact]
    public void NewToolsAreReadOnlyAndRegisteredWithContractParameters()
    {
        var registry = GlobalRegistry.Instance;
        registry.DiscoverTools(typeof(DebugAgentExtensions).Assembly);

        var schemas = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
            .ToDictionary(s => s.GetProperty("function").GetProperty("name").GetString()!, s => s.GetProperty("function").GetProperty("parameters"));

        foreach (var name in new[] { "get_http_client_config", "get_dns_info" })
        {
            var tool = registry.Get(name);
            Assert.NotNull(tool);
            Assert.False(tool.Mutating);
            Assert.Contains(name, registry.OfferedNames());
            Assert.Empty(schemas[name].GetProperty("required").EnumerateArray());
        }

        Assert.Empty(schemas["get_http_client_config"].GetProperty("properties").EnumerateObject());
        var hostname = schemas["get_dns_info"].GetProperty("properties").EnumerateObject().ToList();
        Assert.Equal("hostname", Assert.Single(hostname).Name);
        Assert.Equal("string", hostname[0].Value.GetProperty("type").GetString());

        // README counts: 78 tools (75 read-only + 3 gated) across 26 inspectors.
        Assert.Equal(78, registry.Names().Count);
        Assert.Equal(75, registry.OfferedNames().Count);
        var inspectors = typeof(DebugAgentExtensions).Assembly.GetTypes()
            .Count(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
                .Any(m => m.GetCustomAttribute<DebugToolAttribute>() != null));
        Assert.Equal(26, inspectors);
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
