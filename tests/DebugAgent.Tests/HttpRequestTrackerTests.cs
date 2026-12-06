using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// The HTTP tracker's ring buffer, in-flight table and clock are process-global static
// state: this class shares the non-parallel "TriageTools" collection (defined with
// ResourceLimitsTests) and every test starts from and returns to a clean tracker.
[Collection("TriageTools")]
public class HttpRequestTrackerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private readonly ToolRegistry _registry;

    public HttpRequestTrackerTests()
    {
        HttpRequestTracker.ResetForTests();
        _registry = new ToolRegistry();
        _registry.DiscoverTools(typeof(HttpInspector).Assembly);
    }

    public void Dispose() => HttpRequestTracker.ResetForTests();

    /// <summary>Freezes the tracker clock at <paramref name="start"/>; returns a function that advances it.</summary>
    private static Func<TimeSpan, TimeSpan> FreezeClock(DateTimeOffset start)
    {
        var now = start;
        HttpRequestTracker.UtcNow = () => now;
        return advance =>
        {
            now += advance;
            return now - start;
        };
    }

    // Tools return anonymous objects; go through JSON like the engine does.
    private JsonElement Active(int? limit = null, double? minDurationMs = null)
    {
        var args = new Dictionary<string, object>();
        if (limit != null) args["limit"] = limit.Value;
        if (minDurationMs != null) args["min_duration_ms"] = minDurationMs.Value;
        return JsonSerializer.SerializeToElement(_registry.Execute("get_active_requests", args));
    }

    private static JsonElement Active(JsonElement res, int index) => res.GetProperty("requests")[index];

    private static int CountOf(JsonElement res) => res.GetProperty("count").GetInt32();

    private JsonElement Slow(double? thresholdMs = null, bool rawJsonArgs = false) =>
        JsonSerializer.SerializeToElement(_registry.Execute("get_slow_requests",
            thresholdMs == null ? new Dictionary<string, object>()
            : rawJsonArgs
                ? JsonSerializer.Deserialize<Dictionary<string, object>>($"{{\"threshold_ms\":{thresholdMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}") ?? new()
                : new Dictionary<string, object> { ["threshold_ms"] = thresholdMs.Value }));

    // ---------- begin / end lifecycle ----------

    [Fact]
    public void BeginRequestTracksInFlightRequestsUntilCompleted()
    {
        var advance = FreezeClock(T0);

        // The usage snippet documented in the README.
        var scopeA = HttpRequestTracker.BeginRequest("GET", "/slow", "10.0.0.1");
        var scopeB = HttpRequestTracker.BeginRequest("POST", "/fast", "10.0.0.2");
        advance(TimeSpan.FromMilliseconds(15));
        scopeB.Complete(200);

        var res = Active();
        Assert.Equal(1, res.GetProperty("total").GetInt32()); // the finished request is gone
        var only = Assert.Single(res.GetProperty("requests").EnumerateArray());
        Assert.Equal("/slow", only.GetProperty("path").GetString());
        Assert.Equal("GET", only.GetProperty("method").GetString());
        Assert.Equal("10.0.0.1", only.GetProperty("client").GetString());
        Assert.Equal(15, only.GetProperty("age_ms").GetDouble()); // age advances with the clock
        Assert.Equal(T0, only.GetProperty("started_at").GetDateTimeOffset());
        Assert.Equal(15, res.GetProperty("oldest_age_ms").GetDouble());
        Assert.Equal("in-flight tracking needs handlers wrapped with HttpRequestTracker.BeginRequest", res.GetProperty("tracking_hint").GetString());
        Assert.Empty(res.GetProperty("warnings").EnumerateArray());

        // min_duration_ms filters the list but keeps the real total.
        var filtered = Active(minDurationMs: 3_600_000);
        Assert.Empty(filtered.GetProperty("requests").EnumerateArray());
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        Assert.Equal(15, filtered.GetProperty("oldest_age_ms").GetDouble());
    }

    [Fact]
    public void CompleteIsIdempotentAndRecordsTheRealDuration()
    {
        var advance = FreezeClock(T0);
        var before = HttpRequestTracker.GetAll().Count;

        var scope = HttpRequestTracker.BeginRequest("GET", "/slow", "10.0.0.1");
        advance(TimeSpan.FromMilliseconds(42));
        scope.Complete(500);
        scope.Complete(500);
        scope.Complete(200);

        var after = HttpRequestTracker.GetAll();
        Assert.Equal(before + 1, after.Count); // recorded exactly once
        var last = after[^1];
        Assert.Equal("/slow", last.Path);
        Assert.Equal(500, last.Status); // the first status wins
        Assert.Equal(42, last.DurationMs);
        Assert.Equal("10.0.0.1", last.Client);
        Assert.Equal(T0.AddMilliseconds(42), last.Timestamp);
        Assert.Equal(0, Active().GetProperty("total").GetInt32());
        Assert.Empty(Active().GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public void CompleteIsIdempotentUnderConcurrentCalls()
    {
        var before = HttpRequestTracker.GetAll().Count;
        var scope = HttpRequestTracker.BeginRequest("GET", "/concurrent", "");
        var statuses = new[] { 200, 201, 202, 204, 301, 302, 400, 401, 403, 404, 500, 502, 503, 504 };

        Parallel.ForEach(statuses, status => scope.Complete(status));

        var after = HttpRequestTracker.GetAll();
        Assert.Equal(before + 1, after.Count);
        Assert.Contains(after[^1].Status, statuses);
        Assert.Equal(0, Active().GetProperty("total").GetInt32());
    }

    [Fact]
    public void ActiveRequestsAreOldestFirstAndTruncatedToTheLimit()
    {
        var advance = FreezeClock(T0);
        HttpRequestTracker.BeginRequest("GET", "/a", "1");
        advance(TimeSpan.FromMilliseconds(10));
        HttpRequestTracker.BeginRequest("GET", "/b", "2");
        advance(TimeSpan.FromMilliseconds(10));
        HttpRequestTracker.BeginRequest("POST", "/c", "3");
        advance(TimeSpan.FromMilliseconds(80));
        HttpRequestTracker.BeginRequest("DELETE", "/d", ""); // youngest, no client

        var res = Active(limit: 3);
        Assert.Equal(4, res.GetProperty("total").GetInt32());
        Assert.Equal(100, res.GetProperty("oldest_age_ms").GetDouble());
        var requests = res.GetProperty("requests");
        Assert.Equal(3, requests.GetArrayLength());
        Assert.Equal(new[] { "/a", "/b", "/c" }, requests.EnumerateArray().Select(r => r.GetProperty("path").GetString()).ToArray());
        Assert.Equal(new[] { 100.0, 90.0, 80.0 }, requests.EnumerateArray().Select(r => r.GetProperty("age_ms").GetDouble()).ToArray());
        Assert.Equal(new[] { "1", "2", "3" }, requests.EnumerateArray().Select(r => r.GetProperty("client").GetString()).ToArray());

        var all = Active();
        Assert.Equal(4, all.GetProperty("requests").GetArrayLength());
        Assert.Equal("", Active(all, 3).GetProperty("client").GetString());

        // Zero / negative limits fall back to the default of 20 rather than returning nothing.
        Assert.Equal(4, Active(limit: 0).GetProperty("requests").GetArrayLength());

        Assert.Equal(new[] { "method", "path", "client", "age_ms", "started_at" }, Active(all, 0).EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "total", "oldest_age_ms", "requests", "tracking_hint", "warnings" }, res.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void RequestsInFlightForMoreThan30SecondsAreFlagged()
    {
        var advance = FreezeClock(T0);
        HttpRequestTracker.BeginRequest("GET", "/hung", "10.0.0.9");
        advance(TimeSpan.FromSeconds(45));
        HttpRequestTracker.BeginRequest("GET", "/young", "");
        advance(TimeSpan.FromSeconds(15)); // 60 s and 15 s old

        var res = Active();
        Assert.Equal(2, res.GetProperty("total").GetInt32());
        Assert.Equal(60_000, res.GetProperty("oldest_age_ms").GetDouble());
        var hung = Active(res, 0);
        Assert.Equal("/hung", hung.GetProperty("path").GetString());
        Assert.Equal(60_000, hung.GetProperty("age_ms").GetDouble());
        Assert.Equal(new[] { "1 request(s) in flight for more than 30 s" }, res.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).ToArray());

        advance(TimeSpan.FromSeconds(16));
        Assert.Equal("2 request(s) in flight for more than 30 s", Assert.Single(Active().GetProperty("warnings").EnumerateArray()).GetString());
    }

    [Fact]
    public void ActiveRequestsWithNoTrackingIsEmptyNotAnError()
    {
        var res = Active();

        Assert.Equal(0, res.GetProperty("total").GetInt32());
        Assert.Equal(0, res.GetProperty("oldest_age_ms").GetDouble());
        Assert.Empty(res.GetProperty("requests").EnumerateArray());
        Assert.Empty(res.GetProperty("warnings").EnumerateArray());
    }

    // ---------- get_slow_requests ----------

    [Fact]
    public void SlowRequestsAreSortedByDurationDescending()
    {
        HttpRequestTracker.Record("GET", "/a", 200, 10, "1");
        HttpRequestTracker.Record("GET", "/b", 200, 300, "2");
        HttpRequestTracker.Record("POST", "/c", 500, 50, "3");
        HttpRequestTracker.Record("GET", "/d", 200, 120, "4");
        HttpRequestTracker.Record("GET", "/e", 404, 999, "5");

        var res = Slow();
        Assert.Equal(5, CountOf(res));
        var requests = res.GetProperty("requests");
        Assert.Equal(new[] { "/e", "/b", "/d", "/c", "/a" }, requests.EnumerateArray().Select(r => r.GetProperty("Path").GetString()).ToArray());
        Assert.Equal(new[] { 999.0, 300.0, 120.0, 50.0, 10.0 }, requests.EnumerateArray().Select(r => r.GetProperty("DurationMs").GetDouble()).ToArray());
        // The existing record shape (get_recent_requests) is reused.
        Assert.Equal(new[] { "Timestamp", "Method", "Path", "Status", "DurationMs", "Client" }, requests[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("POST", requests[3].GetProperty("Method").GetString());
        Assert.Equal(500, requests[3].GetProperty("Status").GetInt32());
        Assert.Equal(new[] { "count", "requests" }, res.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void SlowRequestsThresholdFiltersAndCapsAtTwenty()
    {
        HttpRequestTracker.Record("GET", "/a", 200, 10, "");
        HttpRequestTracker.Record("GET", "/b", 200, 100, "");
        HttpRequestTracker.Record("GET", "/c", 200, 300, "");
        HttpRequestTracker.Record("GET", "/d", 200, 999, "");

        Assert.Equal(new[] { "/d", "/c" }, Slow(101).GetProperty("requests").EnumerateArray().Select(r => r.GetProperty("Path").GetString()).ToArray());
        Assert.Equal(2, CountOf(Slow(101)));
        Assert.Equal(new[] { "/d", "/c", "/b" }, Slow(100).GetProperty("requests").EnumerateArray().Select(r => r.GetProperty("Path").GetString()).ToArray()); // inclusive
        Assert.Equal(0, CountOf(Slow(5000)));
        Assert.Empty(Slow(5000).GetProperty("requests").EnumerateArray());
        // A threshold that the model sends as a raw JSON number reaches the tool unchanged.
        Assert.Equal(2, CountOf(Slow(101.5, rawJsonArgs: true)));
        Assert.Equal(4, CountOf(Slow(0))); // no threshold = no filter

        for (var i = 0; i < 30; i++)
            HttpRequestTracker.Record("GET", $"/bulk/{i}", 200, 1000 + i, "");
        var capped = Slow(500);
        Assert.Equal(20, CountOf(capped));
        Assert.Equal(20, capped.GetProperty("requests").GetArrayLength());
        Assert.Equal("/bulk/29", capped.GetProperty("requests")[0].GetProperty("Path").GetString());
        Assert.Equal(1029, capped.GetProperty("requests")[0].GetProperty("DurationMs").GetDouble());
        Assert.Equal("/bulk/10", capped.GetProperty("requests")[19].GetProperty("Path").GetString());
        Assert.Equal(1010, capped.GetProperty("requests")[19].GetProperty("DurationMs").GetDouble());
    }

    // ---------- registry wiring ----------

    [Fact]
    public void ActiveAndSlowRequestsAreReachableThroughTheEngineRegistry()
    {
        _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));
        var advance = FreezeClock(T0);
        HttpRequestTracker.BeginRequest("GET", "/engine", "127.0.0.1");
        advance(TimeSpan.FromMilliseconds(5));

        var active = JsonSerializer.SerializeToElement(GlobalRegistry.Instance.Execute("get_active_requests",
            JsonSerializer.Deserialize<Dictionary<string, object>>("{\"min_duration_ms\":1,\"limit\":5}") ?? new()));
        Assert.Equal(1, active.GetProperty("total").GetInt32());
        Assert.Equal("/engine", active.GetProperty("requests")[0].GetProperty("path").GetString());

        Assert.Equal(0, CountOf(JsonSerializer.SerializeToElement(GlobalRegistry.Instance.Execute("get_slow_requests", new Dictionary<string, object>()))));
        HttpRequestTracker.BeginRequest("GET", "/done", "").Complete(204);
        var slow = JsonSerializer.SerializeToElement(GlobalRegistry.Instance.Execute("get_slow_requests", new Dictionary<string, object> { ["threshold_ms"] = 0.0 }));
        Assert.Equal(1, CountOf(slow));
        Assert.Equal("/done", slow.GetProperty("requests")[0].GetProperty("Path").GetString());
    }
}
