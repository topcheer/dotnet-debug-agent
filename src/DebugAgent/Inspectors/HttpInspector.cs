using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace DebugAgents;

/// <summary>
/// HTTP request ring buffer tracker.
/// </summary>
public static class HttpRequestTracker
{
    private const int MaxSize = 500;
    private static readonly ConcurrentQueue<RequestRecord> _buffer = new();

    // In-flight requests between BeginRequest and the returned scope's Complete.
    private static readonly ConcurrentDictionary<long, ActiveRequest> _active = new();
    private static long _activeSeq;

    // Cumulative counters behind the flight recorder's request rates and latency: they never
    // wrap with the ring buffer, so a rate does not depend on its capacity. Lock-free (long
    // counters; the duration is accumulated in microseconds so Interlocked.Add applies).
    private static long _totalCount;
    private static long _totalDurationUs;
    private static long _total5xx;
    private static long _total4xx;

    /// <summary>Cumulative requests, their total duration (ms) and the 4xx / 5xx counts since start.</summary>
    internal static (long Count, double DurationMs, long Status5xx, long Status4xx) Totals =>
        (Interlocked.Read(ref _totalCount),
         Interlocked.Read(ref _totalDurationUs) / 1000.0,
         Interlocked.Read(ref _total5xx),
         Interlocked.Read(ref _total4xx));

    /// <summary>HTTP requests in flight right now (between BeginRequest and Complete).</summary>
    internal static int ActiveCount => _active.Count;

    /// <summary>Clock behind in-flight ages and durations; swapped by tests.</summary>
    internal static Func<DateTimeOffset> UtcNow = () => DateTimeOffset.UtcNow;

    public static void Record(string method, string path, int status, double durationMs, string client = "")
    {
        _buffer.Enqueue(new RequestRecord(UtcNow(), method, path, status, durationMs, client));
        while (_buffer.Count > MaxSize)
            _buffer.TryDequeue(out _);

        Interlocked.Increment(ref _totalCount);
        Interlocked.Add(ref _totalDurationUs, (long)Math.Round(Math.Max(0, durationMs) * 1000));
        if (status >= 500) Interlocked.Increment(ref _total5xx);
        else if (status >= 400) Interlocked.Increment(ref _total4xx);
    }

    /// <summary>
    /// Registers an in-flight HTTP request and returns the scope to complete when it
    /// finishes. <see cref="ActiveRequestScope.Complete"/> removes the request from the
    /// in-flight table and records it with its real duration; completing twice is a
    /// no-op. Wrap your handlers with it:
    ///
    /// <code>
    /// var scope = HttpRequestTracker.BeginRequest(request.Method, request.Path, clientIp);
    /// // ... run the handler ...
    /// scope.Complete(response.StatusCode);
    /// </code>
    /// </summary>
    public static ActiveRequestScope BeginRequest(string method, string path, string client = "")
    {
        var request = new ActiveRequest(Interlocked.Increment(ref _activeSeq), method, path, client, UtcNow());
        _active[request.Id] = request;
        return new ActiveRequestScope(request);
    }

    internal static List<ActiveRequest> ActiveSnapshot() => _active.Values.ToList();

    internal static void Complete(ActiveRequest request, int status)
    {
        _active.TryRemove(request.Id, out _);
        Record(request.Method, request.Path, status, Math.Max(0, (UtcNow() - request.StartedAt).TotalMilliseconds), request.Client);
    }

    /// <summary>Empties the ring buffer and the in-flight table (test isolation).</summary>
    internal static void ResetForTests()
    {
        _buffer.Clear();
        _active.Clear();
        Interlocked.Exchange(ref _totalCount, 0);
        Interlocked.Exchange(ref _totalDurationUs, 0);
        Interlocked.Exchange(ref _total5xx, 0);
        Interlocked.Exchange(ref _total4xx, 0);
        UtcNow = () => DateTimeOffset.UtcNow;
    }

    public static List<RequestRecord> GetAll() => _buffer.ToList();
}

public record RequestRecord(DateTimeOffset Timestamp, string Method, string Path, int Status, double DurationMs, string Client);

/// <summary>One request tracked between <see cref="HttpRequestTracker.BeginRequest"/> and its completion.</summary>
internal sealed record ActiveRequest(long Id, string Method, string Path, string Client, DateTimeOffset StartedAt);

/// <summary>
/// Handle returned by <see cref="HttpRequestTracker.BeginRequest"/>. Call
/// <see cref="Complete"/> exactly once with the response status; further calls are ignored.
/// </summary>
public sealed class ActiveRequestScope
{
    private readonly ActiveRequest _request;
    private int _completed;

    internal ActiveRequestScope(ActiveRequest request) => _request = request;

    /// <summary>
    /// Removes the request from the in-flight table and records it in the ring buffer with
    /// its real duration. Idempotent: only the first call has an effect.
    /// </summary>
    public void Complete(int status)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        HttpRequestTracker.Complete(_request, status);
    }
}

/// <summary>One in-flight request as reported by get_active_requests.</summary>
public sealed record ActiveRequestEntry(
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("client")] string Client,
    [property: JsonPropertyName("age_ms")] double AgeMs,
    [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt);

public static class HttpInspector
{
    [DebugTool("get_recent_requests", "Get recent HTTP requests from the in-memory ring buffer")]
    public static object GetRecentRequests()
    {
        var reqs = HttpRequestTracker.GetAll();
        reqs.Reverse();
        return new { total = reqs.Count, requests = reqs.Take(50) };
    }

    [DebugTool("get_active_requests", "HTTP requests in flight right now, oldest first, with age; only requests wrapped with HttpRequestTracker.BeginRequest are tracked. Long-lived entries point at stuck handlers or slow downstream calls")]
    public static object GetActiveRequests(
        [ToolParam("Max requests to return (default 20)", Required = false)] int limit = 20,
        [ToolParam("Only requests in flight for at least this long (ms)", Required = false)] double min_duration_ms = 0)
    {
        limit = Math.Clamp(limit <= 0 ? 20 : limit, 1, 200);
        var minMs = min_duration_ms > 0 ? min_duration_ms : 0;

        var now = HttpRequestTracker.UtcNow();
        var active = HttpRequestTracker.ActiveSnapshot();
        var total = active.Count;
        var oldest = 0.0;
        var stuck = 0;
        var entries = new List<ActiveRequestEntry>(total);
        foreach (var r in active)
        {
            var age = (now - r.StartedAt).TotalMilliseconds;
            if (age > oldest) oldest = age;
            if (age > 30000) stuck++;
            if (age >= minMs)
                entries.Add(new ActiveRequestEntry(r.Method, r.Path, r.Client, age, r.StartedAt));
        }

        // Oldest first; entries of equal age keep their start order.
        var ordered = entries
            .OrderByDescending(e => e.AgeMs)
            .ThenBy(e => e.StartedAt)
            .Take(limit)
            .ToList();

        var warnings = new List<string>();
        if (stuck > 0)
            warnings.Add($"{stuck} request(s) in flight for more than 30 s");

        return new
        {
            total,
            oldest_age_ms = oldest,
            requests = ordered,
            tracking_hint = "in-flight tracking needs handlers wrapped with HttpRequestTracker.BeginRequest",
            warnings,
        };
    }

    [DebugTool("get_slow_requests", "Slowest HTTP requests from the in-memory ring buffer, sorted by duration descending (at most 20)")]
    public static object GetSlowRequests([ToolParam("Minimum duration in ms", Required = false)] double threshold_ms = 0)
    {
        IEnumerable<RequestRecord> reqs = HttpRequestTracker.GetAll();
        if (threshold_ms > 0)
            reqs = reqs.Where(r => r.DurationMs >= threshold_ms);
        var slowest = reqs.OrderByDescending(r => r.DurationMs).Take(20).ToList();
        return new { count = slowest.Count, requests = slowest };
    }

    [DebugTool("get_error_requests", "Get all error requests (4xx/5xx status codes)")]
    public static object GetErrorRequests()
    {
        var reqs = HttpRequestTracker.GetAll()
            .Where(r => r.Status >= 400)
            .OrderByDescending(r => r.DurationMs)
            .ToList();
        return new { count = reqs.Count, requests = reqs };
    }

    [DebugTool("get_request_stats", "Get HTTP request statistics: count, P50/P95/P99 latency, error rate")]
    public static object GetRequestStats()
    {
        var reqs = HttpRequestTracker.GetAll();
        if (reqs.Count == 0)
            return new { message = "No requests recorded yet" };

        var durations = reqs.Select(r => r.DurationMs).OrderBy(d => d).ToList();
        var n = durations.Count;
        var errors = reqs.Count(r => r.Status >= 400);

        return new
        {
            total_requests = n,
            error_count = errors,
            error_rate = $"{errors * 100.0 / n:F1}%",
            latency_ms = new
            {
                min = durations[0],
                p50 = durations[Math.Min((int)(0.5 * n), n - 1)],
                p95 = durations[Math.Min((int)(0.95 * n), n - 1)],
                p99 = durations[Math.Min((int)(0.99 * n), n - 1)],
                max = durations[n - 1],
            },
        };
    }
}
