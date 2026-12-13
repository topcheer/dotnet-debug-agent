using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DebugAgents;

/// <summary>
/// Tracks which endpoints have been tested via the testing inspector.
/// </summary>
public static class EndpointTestTracker
{
    private static readonly ConcurrentDictionary<string, TestRecord> _tested = new();

    public static void RecordTest(string method, string path, int status, bool passed)
    {
        var key = $"{method} {path}";
        _tested[key] = new TestRecord(method, path, status, passed, DateTimeOffset.UtcNow);
    }

    public static List<TestRecord> GetAll() => _tested.Values.ToList();
    public static void Clear() => _tested.Clear();
}

public record TestRecord(string Method, string Path, int Status, bool Passed, DateTimeOffset TestedAt);

/// <summary>
/// Endpoint testing inspector — make HTTP requests to own app, batch tests, coverage.
/// </summary>
public static class EndpointTestingInspector
{
    public const string AllowedHostsEnv = "DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS";

    public const string ErrTargetRejected =
        "endpoint target rejected: only loopback hosts or hosts in DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS are allowed";

    internal static TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    internal static TimeSpan BatchTotalBudget = TimeSpan.FromSeconds(25);
    internal const int MaxBatchTests = 20;
    internal const int MaxResponseBodyBytes = 1024 * 1024; // 1 MiB cap on response body reads

    private static readonly SocketsHttpHandler _handler = new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    };

    private static readonly HttpClient _client = new(_handler)
    {
        // Per-request timeout is enforced via a linked CancellationTokenSource on each call.
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static string GetBaseUrl()
    {
        var config = AgentContext.Services?.GetService<IConfiguration>();
        var urls = config?["Urls"]
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
            ?? Environment.GetEnvironmentVariable("DOTNET_URLS")
            ?? "http://localhost:5000";
        return urls.Split(';')[0].Trim();
    }

    private static string BuildTargetUrl(string path) =>
        GetBaseUrl().TrimEnd('/') + "/" + path.TrimStart('/');

    private static HashSet<string> GetAllowedHosts()
    {
        var raw = Environment.GetEnvironmentVariable("DEBUG_AGENT__ENDPOINT_ALLOWED_HOSTS")
            ?? Environment.GetEnvironmentVariable(AllowedHostsEnv)
            ?? "";
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var host = part.Trim();
            if (host.StartsWith('[') && host.EndsWith(']') && host.Length > 2)
                host = host[1..^1];
            if (host.Length > 0)
                set.Add(host);
        }
        return set;
    }

    /// <summary>
    /// Validates the final resolved target URL: http/https only, no userinfo, and host must be
    /// loopback (localhost, 127.0.0.0/8, ::1) or an exact case-insensitive match in
    /// DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS.
    /// </summary>
    public static bool IsEndpointTargetAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;

        var host = uri.DnsSafeHost;
        if (string.IsNullOrEmpty(host))
            return false;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
            return true;

        return GetAllowedHosts().Contains(host);
    }

    private static async Task<(string Text, bool CapExceeded)> ReadBodyLimitedAsync(
        HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var totalRead = 0;
        var capExceeded = false;

        while (true)
        {
            var remaining = maxBytes - totalRead;
            var toRead = remaining > 0 ? Math.Min(buffer.Length, remaining) : 1;
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0)
                break;

            if (remaining <= 0)
            {
                capExceeded = true;
                break;
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        var encoding = Encoding.UTF8;
        var charset = content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrEmpty(charset))
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"')); }
            catch { /* fall back to UTF-8 */ }
        }

        return (encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length), capExceeded);
    }

    [DebugTool("test_endpoint", "Make an HTTP request to the app's own endpoint (5s connect, 10s read/total timeout). Returns status, headers, body, duration_ms.")]
    public static Task<object> TestEndpoint(
        [ToolParam("HTTP method (GET, POST, PUT, DELETE, PATCH); empty = GET", Required = false)] string method,
        [ToolParam("Request path (e.g. /api/orders); must be relative")] string path,
        [ToolParam("JSON string of request headers, e.g. {\"Authorization\":\"Bearer xxx\"}")] string headers = "",
        [ToolParam("Request body (string)")] string body = "") =>
        TestEndpointCoreAsync(method, path, headers, body, RequestTimeout, ToolExecutionContext.CurrentToken);

    private static async Task<object> TestEndpointCoreAsync(
        string method, string path, string headers, string body, TimeSpan timeout, CancellationToken parentToken)
    {
        // A missing or blank method means GET (a default parameter arrives as null here).
        method = string.IsNullOrEmpty(method) ? "GET" : method.Trim().ToUpperInvariant();
        path ??= "";

        var refusal = Refusal(method, path);
        if (refusal != null)
            return new { method, path, error = refusal };

        var url = BuildTargetUrl(path);
        if (!IsEndpointTargetAllowed(url))
            return new { url, method, path, error = ErrTargetRejected };

        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), url);

            // Parse headers
            if (!string.IsNullOrEmpty(headers))
            {
                try
                {
                    var headerDict = JsonSerializer.Deserialize<Dictionary<string, string>>(headers);
                    if (headerDict != null)
                    {
                        foreach (var kv in headerDict)
                        {
                            if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                                continue; // handled separately
                            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }
                    }
                }
                catch { /* ignore bad header JSON */ }
            }

            // Add body
            if (!string.IsNullOrEmpty(body))
            {
                var contentType = "application/json";
                try
                {
                    var headerDict = string.IsNullOrEmpty(headers)
                        ? null
                        : JsonSerializer.Deserialize<Dictionary<string, string>>(headers);
                    if (headerDict != null)
                    {
                        foreach (var kv in headerDict)
                            if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                                contentType = kv.Value;
                    }
                }
                catch { }

                req.Content = new StringContent(body, Encoding.UTF8, contentType);
            }

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken, timeoutCts.Token);
            using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token).ConfigureAwait(false);
            var (respBody, bodyCapExceeded) = await ReadBodyLimitedAsync(resp.Content, MaxResponseBodyBytes, linkedCts.Token).ConfigureAwait(false);
            sw.Stop();

            var respHeaders = resp.Headers
                .ToDictionary(h => h.Key, h => SecretMasker.MaskIfSecret(h.Key, string.Join(", ", h.Value)));

            // Track the test
            var passed = resp.IsSuccessStatusCode;
            EndpointTestTracker.RecordTest(method, path, (int)resp.StatusCode, passed);

            var redactedBody = SecretMasker.RedactStringOrJson(respBody);
            var truncated = bodyCapExceeded || redactedBody.Length > 2000;
            var preview = redactedBody.Length > 2000 ? redactedBody[..2000] : redactedBody;

            return new
            {
                url = SecretMasker.RedactString(url),
                method = method.ToUpperInvariant(),
                status = (int)resp.StatusCode,
                status_text = resp.StatusCode.ToString(),
                duration_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                response_headers = respHeaders,
                body = truncated ? preview + "... (truncated)" : preview,
                body_length = respBody.Length,
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new
            {
                url = SecretMasker.RedactString(url),
                method,
                error = $"Request timed out after {Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))}s",
                duration_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new
            {
                url = SecretMasker.RedactString(url),
                method,
                error = SecretMasker.RedactString(ex.Message),
                duration_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            };
        }
    }

    // Validation shared by test_endpoint and batch_test_endpoints: returns null when the
    // entry may run, otherwise the refusal to report for it.
    private static string? Refusal(string method, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal))
            return "path must be relative and start with \"/\" (the base URL is fixed to this app's own address)";

        if (!GlobalRegistry.IsSafeHttpMethod(method) && !GlobalRegistry.MutatingToolsAllowed)
            return $"{method} {path} is {GlobalRegistry.ErrMutatingDisabled}";

        return null;
    }

    private const string TestsRequired = "tests is required: pass a JSON array of tests, "
        + "e.g. [{\"method\":\"GET\",\"path\":\"/api/orders\",\"expected_status\":200}]";

    [DebugTool("batch_test_endpoints", "Run multiple endpoint tests with expected_status assertions (max 20 tests, 25s total budget). Pass tests as a JSON array.")]
    public static async Task<object> BatchTestEndpoints(
        [ToolParam("JSON array of tests (max 20): [{\"method\":\"GET\",\"path\":\"/api/orders\",\"expected_status\":200}]")] string tests)
    {
        if (string.IsNullOrWhiteSpace(tests))
            return new { error = TestsRequired };

        var testList = new List<object>();
        var truncated = false;
        var budgetExceeded = false;
        var batchStopwatch = Stopwatch.StartNew();
        using var batchBudgetCts = new CancellationTokenSource(BatchTotalBudget);
        using var batchLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, batchBudgetCts.Token);

        try
        {
            var parsed = JsonSerializer.Deserialize<JsonElement[]>(tests);
            if (parsed == null)
                return new { error = "Failed to parse tests JSON" };

            var toRun = parsed;
            if (parsed.Length > MaxBatchTests)
            {
                toRun = parsed[..MaxBatchTests];
                truncated = true;
            }

            foreach (var t in toRun)
            {
                int i = testList.Count;
                if (batchLinkedCts.IsCancellationRequested || batchStopwatch.Elapsed >= BatchTotalBudget)
                {
                    budgetExceeded = true;
                    testList.Add(new { index = i, error = "batch time budget exceeded", passed = false });
                    continue;
                }

                if (t.ValueKind != JsonValueKind.Object)
                {
                    testList.Add(new { index = i, error = "each test must be an object with at least a \"path\"", passed = false });
                    continue;
                }

                var method = t.TryGetProperty("method", out var m) ? m.GetString() ?? "GET" : "GET";
                var path = t.TryGetProperty("path", out var p) ? p.GetString() ?? "/" : "/";
                method = string.IsNullOrEmpty(method) ? "GET" : method.Trim().ToUpperInvariant();

                // Refused entries (unsafe method while mutating tools are off, non-relative
                // path, or disallowed target host) fail individually; the remaining entries still run.
                var refusal = Refusal(method, path);
                if (refusal != null)
                {
                    testList.Add(new { index = i, method, path, error = refusal, passed = false });
                    continue;
                }

                if (!IsEndpointTargetAllowed(BuildTargetUrl(path)))
                {
                    testList.Add(new { index = i, method, path, error = ErrTargetRejected, passed = false });
                    continue;
                }

                // expected_status is optional and accepts a number or a numeric string; anything
                // else falls back to 200 instead of failing the whole batch.
                var expectedStatus = 200;
                if (t.TryGetProperty("expected_status", out var es)
                    && !(es.TryGetInt32(out expectedStatus)
                        || (es.ValueKind == JsonValueKind.String && int.TryParse(es.GetString(), out expectedStatus))))
                {
                    expectedStatus = 200;
                }
                var headers = t.TryGetProperty("headers", out var h) ? h.GetRawText() : "";
                var body = t.TryGetProperty("body", out var b) ? b.GetRawText() : "";

                var remaining = BatchTotalBudget - batchStopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    budgetExceeded = true;
                    testList.Add(new { index = i, method, path, error = "batch time budget exceeded", passed = false });
                    continue;
                }
                var itemTimeout = remaining < RequestTimeout ? remaining : RequestTimeout;
                var result = await TestEndpointCoreAsync(method, path, headers, body, itemTimeout, batchLinkedCts.Token).ConfigureAwait(false);

                int actualStatus = 0;
                try
                {
                    var statusProp = result.GetType().GetProperty("status");
                    if (statusProp != null)
                        actualStatus = (int)statusProp.GetValue(result)!;
                }
                catch { }

                var passed = actualStatus == expectedStatus;
                testList.Add(new
                {
                    index = i,
                    method,
                    path,
                    expected_status = expectedStatus,
                    actual_status = actualStatus,
                    passed,
                    result,
                });
            }
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to parse tests: {ex.Message}" };
        }

        var total = testList.Count;
        var passedCount = testList.Count(t =>
        {
            var p = t.GetType().GetProperty("passed")?.GetValue(t) as bool?;
            return p == true;
        });

        var response = new Dictionary<string, object>
        {
            ["total"] = total,
            ["passed"] = passedCount,
            ["failed"] = total - passedCount,
            ["pass_rate"] = total > 0 ? $"{passedCount * 100.0 / total:F1}%" : "0%",
            ["results"] = testList,
        };
        if (truncated)
        {
            response["truncated"] = true;
            response["max_tests"] = MaxBatchTests;
        }
        if (budgetExceeded)
            response["budget_exceeded"] = true;
        return response;
    }

    [DebugTool("get_endpoint_coverage", "Compare registered endpoints vs tested endpoints")]
    public static object GetEndpointCoverage()
    {
        var tested = EndpointTestTracker.GetAll();
        var testedKeys = tested.Select(t => $"{t.Method} {t.Path}").ToHashSet();

        // Get registered endpoints from the endpoint inspector's data if available
        var registeredEndpoints = new List<string>();
        try
        {
            // Try to read from the ASP.NET Core endpoint data source
            if (AgentContext.Services != null)
            {
                var endpointDataSourceType = Type.GetType("Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, Microsoft.AspNetCore.Routing")
                    ?? Type.GetType("Microsoft.AspNetCore.Routing.EndpointDataSource, Microsoft.AspNetCore.Http.Abstractions")
                    ?? Type.GetType("Microsoft.AspNetCore.Routing.EndpointDataSource, Microsoft.AspNetCore.Routing");

                if (endpointDataSourceType != null)
                {
                    // Get all registered EndpointDataSource instances
                    var sources = (System.Collections.IEnumerable?)AgentContext.Services.GetService(endpointDataSourceType);
                    // If multiple, GetServices returns enumerable
                    if (sources == null)
                    {
                        var getServicesMethod = typeof(ServiceProviderServiceExtensions)
                            .GetMethods()
                            .FirstOrDefault(m => m.Name == "GetServices")
                            ?.MakeGenericMethod(endpointDataSourceType);
                        if (getServicesMethod != null)
                            sources = (System.Collections.IEnumerable?)getServicesMethod.Invoke(null, new object[] { AgentContext.Services });
                    }

                    if (sources != null)
                    {
                        foreach (var source in sources)
                        {
                            var endpointsProp = source.GetType().GetProperty("Endpoints");
                            if (endpointsProp?.GetValue(source) is System.Collections.IEnumerable epList)
                            {
                                foreach (var ep in epList)
                                {
                                    var epType = ep.GetType();
                                    var displayNameProp = epType.GetProperty("DisplayName");
                                    var displayName = displayNameProp?.GetValue(ep)?.ToString() ?? "";

                                    // Try to get route pattern and methods
                                    var metadataProp = epType.GetProperty("Metadata");
                                    var routePattern = "";
                                    var httpMethods = new List<string>();

                                    if (metadataProp?.GetValue(ep) is System.Collections.IEnumerable metadata)
                                    {
                                        foreach (var m in metadata)
                                        {
                                            var mType = m.GetType();
                                            if (mType.Name == "RouteNameMetadata" || mType.Name.Contains("Route"))
                                            {
                                                var patternProp = mType.GetProperty("RoutePattern")
                                                    ?? mType.GetProperty("Template")
                                                    ?? mType.GetProperty("Name");
                                                if (patternProp != null)
                                                    routePattern = patternProp.GetValue(m)?.ToString() ?? routePattern;
                                            }
                                            if (mType.Name == "HttpMethodMetadata" || mType.Name.Contains("HttpMethod"))
                                            {
                                                var methodsProp = mType.GetProperty("HttpMethods");
                                                if (methodsProp?.GetValue(m) is System.Collections.Generic.IReadOnlyList<string> methods)
                                                    httpMethods.AddRange(methods);
                                            }
                                        }
                                    }

                                    registeredEndpoints.Add(displayName);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { }

        var registeredSet = registeredEndpoints.Select(e => e.Trim()).Where(e => !string.IsNullOrEmpty(e)).ToHashSet();
        var untested = registeredSet.Except(testedKeys).ToList();

        return new
        {
            tested_endpoints = tested.Select(t => new { t.Method, t.Path, t.Status, passed = t.Passed }),
            tested_count = tested.Count,
            registered_endpoints = registeredSet,
            registered_count = registeredSet.Count,
            untested_endpoints = untested,
            coverage_pct = registeredSet.Count > 0
                ? $"{Math.Round((double)(registeredSet.Count - untested.Count) / registeredSet.Count * 100, 1)}%"
                : "N/A",
        };
    }
}
