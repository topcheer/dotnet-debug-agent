using System.Reflection;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DebugAgent.Tests;

// Flight recorder tests. Every tool call goes through the registry the way the engine does
// (never the tool function directly) and the recorder runs on a synthetic clock: tests feed
// samples and never depend on wall time. The recorder, the HTTP tracker's counters and the
// hosted sampler are process-global static state, so this class shares the non-parallel
// "TriageTools" collection (defined with ResourceLimitsTests).
[Collection("TriageTools")]
public class MetricHistoryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private readonly ToolRegistry _registry;

    public MetricHistoryTests()
    {
        // Detach any sampler a host in another test left behind, clear the buffer and mark the
        // recorder as started so no test starts the real one lazily.
        MetricHistory.ResetForTests(MetricHistory.DefaultInterval);
        HttpRequestTracker.ResetForTests();
        _registry = new ToolRegistry();
        _registry.DiscoverTools(typeof(DebugEngine).Assembly);
    }

    public void Dispose()
    {
        MetricHistory.Clock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MetricHistory.Collect = MetricHistory.CollectSample;
        HttpRequestTracker.ResetForTests();
        // Leave production behaviour behind: a not-started recorder the next host or tool call starts.
        MetricHistory.ResetForTests(MetricHistory.DefaultInterval, started: false);
    }

    // The i-th tick of a 10 s cadence.
    private static long AtMs(int i) => T0.ToUnixTimeMilliseconds() + i * 10_000L;

    private static MetricSample At(int i, MetricSample sample)
    {
        sample.Ts = AtMs(i);
        return sample;
    }

    private static void FreezeClockAt(int i) => MetricHistory.Clock = () => AtMs(i);

    private JsonElement History(string metric, double? lastMinutes = null, int? maxPoints = null)
    {
        var args = new Dictionary<string, object> { ["metric"] = metric };
        if (lastMinutes != null) args["last_minutes"] = lastMinutes.Value;
        if (maxPoints != null) args["max_points"] = maxPoints.Value;
        return JsonSerializer.SerializeToElement(_registry.Execute("get_metric_history", args));
    }

    private JsonElement HistoryRaw(string jsonArgs) =>
        JsonSerializer.SerializeToElement(_registry.Execute("get_metric_history",
            JsonSerializer.Deserialize<Dictionary<string, object>>(jsonArgs) ?? new()));

    private JsonElement Trends(double? lastMinutes = null) =>
        JsonSerializer.SerializeToElement(_registry.Execute("get_metric_trends",
            lastMinutes == null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["last_minutes"] = lastMinutes.Value }));

    private static void WantNumber(string what, JsonElement got, double want)
    {
        Assert.True(got.ValueKind == JsonValueKind.Number, $"{what} = {got}, want the number {want}");
        Assert.True(Math.Abs(got.GetDouble() - want) <= 1e-3, $"{what} = {got}, want {want}");
    }

    // ---------- get_metric_history ----------

    [Fact]
    public void GaugeWindowDownsamplingAndRisingTrend()
    {
        for (var i = 0; i < 120; i++)
            MetricHistory.Record(At(i, new MetricSample { RssBytes = 100 + i }));
        FreezeClockAt(120);

        var res = History("rss_bytes", lastMinutes: 10, maxPoints: 30);
        Assert.False(res.TryGetProperty("error", out _), res.GetRawText());

        // The window covers the last 10 of the 20 minutes: samples 60..119.
        Assert.Equal(60, res.GetProperty("sample_count").GetInt32());
        Assert.Equal(120, res.GetProperty("total_samples").GetInt32());
        var pts = res.GetProperty("points");
        Assert.Equal(30, pts.GetArrayLength());
        var first = pts[0];
        var last = pts[pts.GetArrayLength() - 1];
        Assert.True(first[0].GetInt64() < last[0].GetInt64() && first[1].GetDouble() < last[1].GetDouble(),
            $"points are not oldest-first and increasing: {first} ... {last}");

        var summary = res.GetProperty("summary");
        Assert.Equal("rising", summary.GetProperty("trend").GetString());
        // First third of the window averages 169.5, last third 209.5: +23.6%.
        WantNumber("change_percent", summary.GetProperty("change_percent"), 23.5988);
        WantNumber("summary.first", summary.GetProperty("first"), 160);
        WantNumber("summary.last", summary.GetProperty("last"), 219);
        WantNumber("summary.min", summary.GetProperty("min"), 160);
        WantNumber("summary.max", summary.GetProperty("max"), 219);
        WantNumber("window_minutes", res.GetProperty("window_minutes"), 10);
        WantNumber("retention_minutes", res.GetProperty("retention_minutes"), 120);
        Assert.Equal(10, res.GetProperty("sampling_interval_seconds").GetInt32());
        Assert.True(res.GetProperty("available").GetBoolean());
        Assert.Equal("bytes", res.GetProperty("unit").GetString());
        Assert.Equal("gauge", res.GetProperty("kind").GetString());
        Assert.Equal("rss_bytes", res.GetProperty("metric").GetString());
        WantNumber("latest_sample_age_seconds", res.GetProperty("latest_sample_age_seconds"), 10); // clock at tick 120, last sample at 119
        // 60 samples in the window, 30 buckets: two samples averaged per point.
        WantNumber("points[0]", first[1], 160.5);
    }

    [Fact]
    public void IntervalMetricsAreDerivedFromTheCumulativeCounters()
    {
        double[] counts = { 0, 6, 6, 18 }, durations = { 0, 600, 600, 5400 }, e5 = { 0, 1, 1, 1 }, e4 = { 0, 1, 1, 2 }, errs = { 0, 0, 5, 5 };
        for (var i = 0; i < counts.Length; i++)
        {
            MetricHistory.Record(At(i, new MetricSample
            {
                RequestCount = counts[i], RequestMsTotal = durations[i], Response5xx = e5[i], Response4xx = e4[i], ErrorCount = errs[i],
            }));
        }
        FreezeClockAt(3);

        var cases = new Dictionary<string, double?[]>
        {
            ["request_rate"] = new double?[] { 0.6, 0, 1.2 },
            ["request_latency_ms"] = new double?[] { 100, null, 400 }, // no request completed in the second interval
            ["response_5xx_rate"] = new double?[] { 0.1, 0, 0 },
            ["response_4xx_rate"] = new double?[] { 0.1, 0, 0.1 },
            ["error_rate"] = new double?[] { 0, 0.5, 0 },
        };
        foreach (var (metric, want) in cases)
        {
            var res = History(metric);
            Assert.False(res.TryGetProperty("error", out _), res.GetRawText());
            var pts = res.GetProperty("points");
            Assert.Equal(want.Length, pts.GetArrayLength());
            for (var i = 0; i < want.Length; i++)
            {
                var point = pts[i];
                Assert.Equal(AtMs(i + 1), point[0].GetInt64()); // the first sample has no interval value
                if (want[i] == null) Assert.Equal(JsonValueKind.Null, point[1].ValueKind);
                else WantNumber($"{metric}[{i}]", point[1], want[i]!.Value);
            }
            Assert.Equal("per_interval", res.GetProperty("kind").GetString());
        }

        // A counter that goes backwards (tracker reset) never yields a negative rate.
        MetricHistory.Record(At(4, new MetricSample { RequestCount = 1, RequestMsTotal = 10 }));
        WantNumber("reset request_rate", History("request_rate").GetProperty("points")[3][1], 0);
    }

    [Fact]
    public void RequiredAndUnknownMetricArePlainErrors()
    {
        var missing = History("");
        Assert.Contains("metric is required", missing.GetProperty("error").GetString());

        var unknown = History("nope");
        var error = unknown.GetProperty("error").GetString();
        Assert.Contains("unknown metric \"nope\"", error);
        Assert.Contains("gc_pause_ms", error);
        Assert.Contains("threadpool_queue_length", error);
    }

    [Fact]
    public void BeforeTheFirstSampleBothToolsSaySo()
    {
        var res = History("heap_used_bytes");
        Assert.Contains("No metric samples yet", res.GetProperty("message").GetString());
        Assert.Empty(res.GetProperty("points").EnumerateArray());
        Assert.Equal(0, res.GetProperty("sample_count").GetInt32());
        Assert.Equal("unknown", res.GetProperty("summary").GetProperty("trend").GetString());
        Assert.Equal(new[] { "metric", "kind", "unit", "description", "window_minutes", "sampling_interval_seconds", "retention_minutes", "total_samples", "message", "sample_count", "points", "summary" },
            res.EnumerateObject().Select(p => p.Name));

        var trends = Trends();
        Assert.Contains("No metric samples yet", trends.GetProperty("message").GetString());
        Assert.Empty(trends.GetProperty("trends").EnumerateArray());
        Assert.Equal(0, trends.GetProperty("sample_count").GetInt32());
    }

    [Fact]
    public void DisabledRecorderAnswersWithTheVariableName()
    {
        MetricHistory.ResetForTests(0);
        foreach (var name in new[] { "get_metric_history", "get_metric_trends" })
        {
            var args = name == "get_metric_history" ? new Dictionary<string, object> { ["metric"] = "rss_bytes" } : new Dictionary<string, object>();
            var res = JsonSerializer.SerializeToElement(_registry.Execute(name, args));
            Assert.Equal("metric history is disabled: DEBUG_AGENT_METRICS_INTERVAL_SECONDS=0", res.GetProperty("error").GetString());
            Assert.Equal(0, res.GetProperty("sampling_interval_seconds").GetInt32());
        }
    }

    [Fact]
    public void MetricNeverMeasuredIsUnavailable()
    {
        for (var i = 0; i < 3; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = 1 }));
        FreezeClockAt(2 + 12); // beyond the start-up window: no young-history note

        var res = History("rss_bytes");
        Assert.False(res.GetProperty("available").GetBoolean());
        Assert.Equal("rss_bytes is not available on this platform or runtime", res.GetProperty("message").GetString());
        Assert.False(res.TryGetProperty("note", out _)); // the availability message replaces the notes

        var trends = Trends();
        var unavailable = trends.GetProperty("unavailable_metrics").EnumerateArray().Select(m => m.GetString()).ToList();
        Assert.Contains("rss_bytes", unavailable);
        Assert.DoesNotContain("heap_used_bytes", unavailable);
        Assert.Equal(new[] { "heap_used_bytes" }, trends.GetProperty("trends").EnumerateArray().Select(t => t.GetProperty("metric").GetString()));
    }

    // ---------- get_metric_trends ----------

    [Fact]
    public void TrendsAreMostChangedFirstWithThresholdAndShortWindowNote()
    {
        for (var i = 0; i < 6; i++)
            MetricHistory.Record(At(i, new MetricSample { RssBytes = 100 + 20 * i, HeapUsedBytes = 50 }));
        FreezeClockAt(5);

        var res = Trends();
        var trends = res.GetProperty("trends");
        Assert.Equal(2, trends.GetArrayLength());
        var top = trends[0];
        Assert.Equal("rss_bytes", top.GetProperty("metric").GetString());
        Assert.Equal("rising", top.GetProperty("trend").GetString());
        // First third of the window averages 110, last third 190: +72.7%.
        WantNumber("rss change_percent", top.GetProperty("change_percent"), 72.7273);
        WantNumber("rss current", top.GetProperty("current"), 200);
        WantNumber("rss first", top.GetProperty("first"), 100);
        WantNumber("rss last", top.GetProperty("last"), 200);
        WantNumber("rss min", top.GetProperty("min"), 100);
        WantNumber("rss max", top.GetProperty("max"), 200);
        Assert.Equal("bytes", top.GetProperty("unit").GetString());
        Assert.Equal("gauge", top.GetProperty("kind").GetString());
        Assert.Equal(new[] { "metric", "kind", "unit", "description", "current", "first", "last", "min", "max", "avg", "change_percent", "trend" },
            top.EnumerateObject().Select(p => p.Name));

        var calm = trends[1];
        Assert.Equal("heap_used_bytes", calm.GetProperty("metric").GetString());
        Assert.Equal("flat", calm.GetProperty("trend").GetString());
        WantNumber("heap change_percent", calm.GetProperty("change_percent"), 0);
        Assert.False(calm.TryGetProperty("note", out _));

        var unavailable = res.GetProperty("unavailable_metrics").EnumerateArray().Select(m => m.GetString()).ToList();
        foreach (var name in new[] { "cpu_percent", "request_rate", "threadpool_queue_length", "open_fds" })
            Assert.Contains(name, unavailable);
        Assert.Equal(6, res.GetProperty("sample_count").GetInt32());
        WantNumber("trend_threshold_percent", res.GetProperty("trend_threshold_percent"), 10);
        Assert.Equal(new[] { "window_minutes", "sampling_interval_seconds", "retention_minutes", "total_samples", "trend_threshold_percent", "trends", "sample_count", "latest_sample_age_seconds", "unavailable_metrics", "note" },
            res.EnumerateObject().Select(p => p.Name));
        // Six samples cover 50 s of a 10-minute window: start-up note only.
        Assert.Equal("history covers only 50 s since the agent was mounted: start-up effects can dominate trends", res.GetProperty("note").GetString());

        // A window that only covers the last two samples says so instead of presenting a
        // two-point trend as a finding. The numbers arrive as raw JSON like the engine sends them.
        var shortWindow = Trends(0.25);
        Assert.Equal(2, shortWindow.GetProperty("sample_count").GetInt32());
        Assert.Equal("only 2 sample(s) in the window: trends become meaningful after a few minutes; history covers only 50 s since the agent was mounted: start-up effects can dominate trends",
            shortWindow.GetProperty("note").GetString());
    }

    [Fact]
    public void MetricRisingFromZeroCountsAsRisingWithoutAChangePercent()
    {
        var values = new double?[] { 0, 0, 0, 5, 10, 20 };
        for (var i = 0; i < values.Length; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = values[i]!.Value, RssBytes = 100 + i }));
        FreezeClockAt(5);

        var trends = Trends().GetProperty("trends");
        Assert.Equal("heap_used_bytes", trends[0].GetProperty("metric").GetString()); // ahead of rss_bytes (+4.8%)
        Assert.Equal("rising", trends[0].GetProperty("trend").GetString());
        Assert.Equal(JsonValueKind.Null, trends[0].GetProperty("change_percent").ValueKind);
        Assert.Equal("was zero at the start of the window", trends[0].GetProperty("note").GetString());
        WantNumber("heap current", trends[0].GetProperty("current"), 20);
    }

    [Fact]
    public void FallingTrendAndNoValueInTheWindow()
    {
        for (var i = 0; i < 6; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = 1000 - 100 * i }));
        FreezeClockAt(5);
        Assert.Equal("falling", History("heap_used_bytes").GetProperty("summary").GetProperty("trend").GetString());

        // An old-only series: the window (now at tick 1000) holds no value at all.
        FreezeClockAt(1000);
        var res = History("heap_used_bytes");
        Assert.Equal(0, res.GetProperty("sample_count").GetInt32());
        Assert.Empty(res.GetProperty("points").EnumerateArray());
        Assert.Equal("unknown", res.GetProperty("summary").GetProperty("trend").GetString());
        Assert.Equal("no value in the window: Bytes allocated on the managed heap (GC.GetTotalMemory)", res.GetProperty("note").GetString());
        // Old buffer: the start-up note is gone and the sample_count note is absent.
        Assert.DoesNotContain("sample(s)", res.GetProperty("note").GetString());

        // Fewer than three values in the window: the history tool says so too.
        FreezeClockAt(5);
        var few = History("heap_used_bytes", lastMinutes: 0.25);
        Assert.Equal(2, few.GetProperty("sample_count").GetInt32());
        Assert.Equal("only 2 sample(s) in the window: trends become meaningful after a few minutes; history covers only 50 s since the agent was mounted: start-up effects can dominate trends",
            few.GetProperty("note").GetString());
    }

    [Fact]
    public void YoungHistoryNoteDisappearsOnceTheBufferReachesBackTwoMinutes()
    {
        for (var i = 0; i < 6; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = i }));
        FreezeClockAt(5); // 50 s after mount
        foreach (var tool in new[] { History("heap_used_bytes"), Trends() })
            Assert.Contains("history covers only 50 s since the agent was mounted", tool.GetProperty("note").GetString());

        FreezeClockAt(5 + 12); // 120 s after mount
        var trends = Trends();
        Assert.Equal(6, trends.GetProperty("sample_count").GetInt32());
        Assert.False(trends.TryGetProperty("note", out _), trends.GetRawText());
    }

    // ---------- retention, downsampling limits ----------

    [Fact]
    public void RingKeepsTheLast720SamplesAndClampsTheWindowToTheRetention()
    {
        for (var i = 0; i < MetricHistory.Capacity + 10; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = i }));

        var (samples, interval) = MetricHistory.Snapshot();
        Assert.Equal(MetricHistory.Capacity, samples.Length);
        Assert.Equal(AtMs(10), samples[0].Ts);
        Assert.Equal(AtMs(MetricHistory.Capacity + 9), samples[^1].Ts);
        Assert.Equal(10, interval);

        FreezeClockAt(MetricHistory.Capacity + 9);
        var res = History("heap_used_bytes", lastMinutes: 100000);
        WantNumber("window_minutes", res.GetProperty("window_minutes"), 120);
        Assert.Equal(MetricHistory.Capacity, res.GetProperty("sample_count").GetInt32());
        Assert.Equal(60, res.GetProperty("points").GetArrayLength()); // the default max_points
    }

    [Fact]
    public void MaxPointsIsCappedAt300()
    {
        for (var i = 0; i < 400; i++)
            MetricHistory.Record(At(i, new MetricSample { HeapUsedBytes = i }));
        FreezeClockAt(399);
        var res = History("heap_used_bytes", lastMinutes: 120, maxPoints: 5000);
        Assert.Equal(300, res.GetProperty("points").GetArrayLength());
        // A non-positive max_points falls back to the default instead of returning nothing.
        Assert.Equal(60, History("heap_used_bytes", maxPoints: 0).GetProperty("points").GetArrayLength());
        // Raw JSON arguments (the engine's dictionary of JsonElements) reach the tool unchanged.
        var raw = HistoryRaw("{\"metric\":\"heap_used_bytes\",\"last_minutes\":120,\"max_points\":7}");
        Assert.Equal(7, raw.GetProperty("points").GetArrayLength());
    }

    // ---------- sampler ----------

    [Fact]
    public async Task CollectorFailureDropsTheSampleAndTheLoopContinues()
    {
        var explosions = 0;
        MetricHistory.Collect = () => { explosions++; throw new InvalidOperationException("collector exploded"); };
        MetricHistory.SampleNow();
        Assert.Empty(MetricHistory.Snapshot().Samples);
        Assert.Equal(1, explosions);

        // The real loop body with an injected tick source: the first tick explodes, the next two record.
        var tick = 0;
        MetricHistory.Collect = () =>
        {
            if (tick == 1) throw new InvalidOperationException("collector exploded");
            return At(tick, new MetricSample { HeapUsedBytes = tick });
        };
        using var stop = new CancellationTokenSource();
        await MetricHistory.RunLoopAsync(stop.Token, _ =>
        {
            tick++;
            if (tick > 3) stop.Cancel();
            return Task.FromResult(!stop.IsCancellationRequested);
        });

        var samples = MetricHistory.Snapshot().Samples;
        Assert.Equal(new[] { AtMs(2), AtMs(3) }, samples.Select(s => s.Ts).ToArray());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, MetricHistory.DefaultInterval)]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(3600, 3600)]
    [InlineData(5000, MetricHistory.DefaultInterval)]
    public void IntervalNormalisation(int configured, int effective)
    {
        Assert.Equal(effective, MetricHistory.NormalizeInterval(configured));
    }

    [Fact]
    public void FirstStartWinsAndTheFirstSampleIsImmediate()
    {
        MetricHistory.ResetForTests(started: false);

        MetricHistory.Start(3600);
        MetricHistory.Start(1); // ignored: the first start wins
        try
        {
            Assert.Equal(3600, MetricHistory.Interval);
            Assert.True(MetricHistory.IsLoopRunning);
            var samples = MetricHistory.Snapshot().Samples;
            Assert.True(samples.Length >= 1, "the first sample is taken synchronously on start");
            var first = samples[0];
            Assert.True(first.HeapUsedBytes > 0 && first.RssBytes > 0, $"the real collector recorded no heap/rss value: {first}");
            Assert.NotNull(first.GcCount);
            Assert.NotNull(first.ThreadPoolQueueLength);
            Assert.NotNull(first.CpuSecondsTotal);
        }
        finally
        {
            MetricHistory.Stop();
        }

        // The disabled recorder never starts and says so through the tools.
        MetricHistory.ResetForTests(started: false);
        MetricHistory.Start(0);
        Assert.Equal(0, MetricHistory.Interval);
        Assert.False(MetricHistory.IsLoopRunning);
        Assert.Empty(MetricHistory.Snapshot().Samples);
        Assert.Equal("metric history is disabled: DEBUG_AGENT_METRICS_INTERVAL_SECONDS=0", Trends().GetProperty("error").GetString());
    }

    [Fact]
    public async Task HostedServiceStartsTheSamplerOnceAndStopsItOnShutdown()
    {
        MetricHistory.ResetForTests(started: false);
        await using (var app = await TestHostFactory.CreateAsync(cfg => cfg.MetricsIntervalSeconds = 7))
        {
            var registry = GlobalRegistry.Instance;
            registry.DiscoverTools(typeof(DebugAgentExtensions).Assembly);
            Assert.True(MetricHistory.IsLoopRunning, "the host did not start the sampler");
            Assert.Equal(7, MetricHistory.Interval);
            Assert.True(MetricHistory.SampleCount >= 1, "the first sample is taken when the host starts");
            var tool = JsonSerializer.SerializeToElement(registry.Execute("get_metric_trends", new Dictionary<string, object>()));
            Assert.False(tool.TryGetProperty("error", out _), tool.GetRawText());
            Assert.True(tool.GetProperty("total_samples").GetInt32() >= 1, tool.GetRawText());

            // A second host in the same process changes nothing: the first start wins.
            MetricHistory.Start(1);
            Assert.Equal(7, MetricHistory.Interval);

            // Host shutdown (what app.Run() does on SIGTERM / Ctrl+C) stops the loop.
            await app.App.StopAsync();
            await WaitLoopEndedAsync();
            Assert.Equal(7, MetricHistory.Interval); // the retained samples stay readable
            Assert.True(MetricHistory.SampleCount >= 1);
        }
    }

    private static async Task WaitLoopEndedAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (MetricHistory.IsLoopRunning && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.False(MetricHistory.IsLoopRunning, "the sampler loop outlived the host");
    }

    [Fact]
    public async Task DisabledAgentNeverStartsTheSampler()
    {
        MetricHistory.ResetForTests(started: false);
        await using (var app = await TestHostFactory.CreateAsync(cfg => cfg.Enabled = false))
        {
            Assert.False(MetricHistory.IsLoopRunning);
            Assert.Equal(0, MetricHistory.SampleCount);
        }
    }

    // ---------- real collector + counters ----------

    [Fact]
    public void RealCollectorSeesTheTrackerAndErrorCounters()
    {
        var before = MetricHistory.CollectSample();
        Thread.Sleep(5); // a measurable interval for cpu_percent
        HttpRequestTracker.Record("GET", "/ok", 200, 5, "c");
        HttpRequestTracker.Record("GET", "/boom", 500, 25, "c");
        HttpRequestTracker.Record("GET", "/nf", 404, 1, "c");
        ErrorTracker.RecordError(new InvalidOperationException("captured"), "/boom");
        var scope = HttpRequestTracker.BeginRequest("GET", "/slow", "c");
        var after = MetricHistory.CollectSample();
        scope.Complete(200);

        static void Delta(string what, double? got, double want) =>
            Assert.True(got != null && Math.Abs(got.Value - want) < 1e-6, $"{what} delta = {got}, want {want}");
        Delta("request count", after.RequestCount - before.RequestCount, 3);
        Delta("5xx", after.Response5xx - before.Response5xx, 1);
        Delta("4xx", after.Response4xx - before.Response4xx, 1);
        Delta("duration", after.RequestMsTotal - before.RequestMsTotal, 31);
        Delta("errors", after.ErrorCount - before.ErrorCount, 1);
        Delta("active", after.ActiveRequests - before.ActiveRequests, 1);
        // The completion of the in-flight request is counted once (idempotent scope).
        scope.Complete(500);
        var final = MetricHistory.CollectSample();
        Delta("count after completion", final.RequestCount - after.RequestCount, 1);
        Delta("5xx after completion", final.Response5xx - after.Response5xx, 0); // the first status wins

        foreach (var (what, value) in new (string, double?)[]
         {
             ("heap", after.HeapUsedBytes), ("gc_count", after.GcCount), ("threadpool queue", after.ThreadPoolQueueLength),
             ("rss", after.RssBytes), ("threads", after.ThreadCount),
             ("gc pause", after.GcPauseMsTotal), ("cpu seconds", after.CpuSecondsTotal),
         })
            Assert.True(value != null, $"{what} missing from the real sample");
        Assert.True(after.RssBytes > 0 && after.HeapUsedBytes > 0 && after.ThreadCount > 0,
            $"implausible process values: rss {after.RssBytes} heap {after.HeapUsedBytes} threads {after.ThreadCount}");
        Assert.True(after.CpuPercent != null && after.CpuPercent >= 0, $"cpu_percent = {after.CpuPercent}, want a non-negative value");
        Assert.True(after.GcPauseMsTotal >= 0 && final.GcPauseMsTotal >= after.GcPauseMsTotal, "gc pause total went backwards");
        Assert.True(final.GcCount >= after.GcCount, "gc_count went backwards");
        // open_fds comes from procfs only; other platforms report null (handle_count is the alternative).
        if (OperatingSystem.IsLinux()) Assert.NotNull(after.OpenFds);
        else Assert.Null(after.OpenFds);
        // The runtime on macOS reports no handle count at all: that is null, never a fake 0.
        if (OperatingSystem.IsMacOS()) Assert.Null(after.HandleCount);
        else Assert.True(after.HandleCount > 0, $"handle_count = {after.HandleCount}");
    }

    // ---------- registry wiring ----------

    [Fact]
    public void BothToolsAreReadOnlyOfferedToTheModelAndCategorisedAsMetrics()
    {
        GlobalRegistry.SetAllowMutatingTools(false);
        try
        {
            var registry = GlobalRegistry.Instance;
            registry.DiscoverTools(typeof(DebugAgentExtensions).Assembly);
            var offered = registry.OfferedNames();

            foreach (var name in new[] { "get_metric_history", "get_metric_trends" })
            {
                var tool = registry.Get(name);
                Assert.NotNull(tool);
                Assert.False(tool!.Mutating, $"{name} must never be mutating");
                Assert.Contains(name, offered);
                var category = typeof(DebugEngine).GetMethod("ExtractCategory", BindingFlags.NonPublic | BindingFlags.Static)!
                    .Invoke(null, new object?[] { name });
                Assert.Equal("Metrics", category);
            }

            var schema = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
                .Single(s => s.GetProperty("function").GetProperty("name").GetString() == "get_metric_history")
                .GetProperty("function").GetProperty("parameters");
            Assert.Equal(new[] { "metric", "last_minutes", "max_points" }, schema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
            Assert.Equal(new[] { "metric" }, schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
            Assert.Equal("integer", schema.GetProperty("properties").GetProperty("max_points").GetProperty("type").GetString());
            Assert.Equal("number", schema.GetProperty("properties").GetProperty("last_minutes").GetProperty("type").GetString());
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }
    }
}
