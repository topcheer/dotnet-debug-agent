using System.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace DebugAgents;

/// <summary>
/// One tick of the flight recorder. A null value is a value the platform cannot provide
/// (reported as null); "since previous" values (<see cref="CpuPercent"/>, the rates derived
/// from the cumulative counters) describe the interval that ended at <see cref="Ts"/>.
/// </summary>
public struct MetricSample
{
    /// <summary>Unix time in milliseconds.</summary>
    public long Ts;

    public double? RssBytes;             // resident set size
    public double? HeapUsedBytes;        // bytes allocated on the managed heap
    public double? CpuSecondsTotal;      // cumulative user+system CPU time of the process
    public double? CpuPercent;           // CPU time since the previous sample, percent of one core
    public double? ThreadCount;          // OS threads
    public double? OpenFds;              // open file descriptors (Linux procfs)
    public double? ActiveRequests;       // HTTP requests in flight (0 when nothing is wrapped with BeginRequest)
    public double? GcCount;              // GC cycles completed since the agent was mounted
    public double? GcPauseMsTotal;       // cumulative GC pause time, ms
    public double? RequestCount;         // HTTP requests recorded by the tracker, cumulative
    public double? RequestMsTotal;       // their total duration, ms, cumulative
    public double? Response5xx;          // cumulative 5xx responses
    public double? Response4xx;          // cumulative 4xx responses
    public double? ErrorCount;           // errors captured by ErrorTracker.RecordError, cumulative
    public double? ThreadPoolQueueLength; // .NET-specific extra
    public double? HandleCount;          // .NET-specific extra
}

/// <summary>
/// Flight recorder: samples a fixed set of process metrics every
/// DEBUG_AGENT_METRICS_INTERVAL_SECONDS seconds, keeps the last 720 samples in a bounded
/// ring buffer and serves them through get_metric_history / get_metric_trends, so the model
/// can answer "is it growing", "when did it start" and "is it getting worse" instead of only
/// "how is it right now".
///
/// The recorder only observes: one background task that stops with the host
/// (<see cref="MetricSamplerService"/>), a fixed-size buffer, no allocation proportional to
/// the load of the host, and a sample whose collector throws is dropped instead of
/// propagated. Metric names and their meaning are shared verbatim with the other debug-agent
/// ports; keep them aligned.
/// </summary>
public static class MetricHistory
{
    public const string IntervalEnvName = "DEBUG_AGENT_METRICS_INTERVAL_SECONDS";
    public const int DefaultInterval = 10;
    public const int MaxInterval = 3600;
    public const int Capacity = 720; // samples kept (2 h at the default interval)

    private const double DefaultWindowMinutes = 10.0;
    private const double MaxWindowMinutes = 1440.0;
    private const int DefaultPoints = 60;
    private const int MaxPoints = 300;
    private const double TrendThresholdPercent = 10.0;
    private const double YoungHistorySeconds = 120; // below this age the buffer still reflects start-up

    private static readonly object Gate = new();
    private static readonly MetricSample[] Ring = new MetricSample[Capacity];
    private static int _len;
    private static int _next;
    private static int _interval = DefaultInterval; // seconds between samples; 0 = disabled
    private static bool _started;                   // the sampler was started (or explicitly disabled)
    private static CancellationTokenSource? _stop;  // cancelled to end a running sampler loop
    private static Task? _loop;

    // Swapped by tests so the recorder and the tools run on a synthetic clock.
    internal static Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal static Func<MetricSample> Collect = CollectSample;

    /// <summary>Normalises the configured interval: 0 disables sampling, anything else outside 1..3600 falls back to the default.</summary>
    internal static int NormalizeInterval(int seconds) =>
        seconds == 0 ? 0 : seconds < 0 || seconds > MaxInterval ? DefaultInterval : seconds;

    /// <summary>
    /// Begins sampling once per process. The first start wins: a later call with another interval
    /// neither restarts the loop nor changes the reported cadence. 0 disables the recorder (the
    /// tools then say so). The first sample is taken immediately so there is data right after mount.
    /// </summary>
    public static void Start(int intervalSeconds)
    {
        var interval = NormalizeInterval(intervalSeconds);
        CancellationTokenSource stop;
        lock (Gate)
        {
            if (_started) return;
            _started = true;
            _interval = interval;
            if (interval == 0) return;
            _stop = stop = new CancellationTokenSource();
        }

        // Outside the lock: a collector must never run while the buffer is held, and a
        // collector that throws is dropped by SampleNow, never propagated to the host.
        SampleNow();
        var token = stop.Token;
        var loop = Task.Run(() => RunPeriodicAsync(interval, token));
        lock (Gate) _loop = loop; // a Stop() in between already cancelled the token: the loop exits at once
    }

    /// <summary>
    /// Ends a running loop (host shutdown). The retained samples stay readable; the recorder
    /// counts as started, so nothing restarts it behind the host's back.
    /// </summary>
    public static void Stop()
    {
        lock (Gate)
        {
            _stop?.Cancel();
            _stop = null;
        }
    }

    /// <summary>Seconds between samples (0 = disabled); the effective, normalised value.</summary>
    public static int Interval
    {
        get { lock (Gate) return _interval; }
    }

    /// <summary>Number of samples currently retained (at most <see cref="Capacity"/>).</summary>
    public static int SampleCount
    {
        get { lock (Gate) return _len; }
    }

    internal static bool IsLoopRunning
    {
        get { lock (Gate) return _loop is { IsCompleted: false }; }
    }

    /// <summary>
    /// Covers callers that use the registry without a host (ExecuteTool from their own loop):
    /// the recorder starts lazily with the environment interval. A host that disabled it stays
    /// disabled, because "started" is what a disabled recorder is too.
    /// </summary>
    internal static void EnsureStarted()
    {
        lock (Gate)
        {
            if (_started) return;
        }
        Start(AgentConfig.EnvInt("METRICS_INTERVAL_SECONDS", DefaultInterval));
    }

    // The loop body is shared with tests, which inject their own tick source so that no
    // test waits on wall time.
    internal static async Task RunLoopAsync(CancellationToken stop, Func<CancellationToken, Task<bool>> nextTick)
    {
        try
        {
            while (await nextTick(stop).ConfigureAwait(false))
                SampleNow();
        }
        catch (OperationCanceledException)
        {
            // Host shutdown.
        }
    }

    private static async Task RunPeriodicAsync(int intervalSeconds, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        await RunLoopAsync(stop, token => timer.WaitForNextTickAsync(token).AsTask()).ConfigureAwait(false);
    }

    /// <summary>Takes one sample. A collector that throws has its sample dropped: the recorder must never change how the host application fails.</summary>
    public static void SampleNow()
    {
        // The runtime switch pauses the recorder: no sample while the gate is closed. The
        // retained history stays and sampling resumes when the gate opens.
        if (!RuntimeSwitch.Enabled) return;

        MetricSample sample;
        try
        {
            sample = Collect();
        }
        catch (Exception)
        {
            return;
        }
        Record(sample);
    }

    /// <summary>Appends one sample to the ring buffer, dropping the oldest once it is full.</summary>
    public static void Record(MetricSample sample)
    {
        lock (Gate)
        {
            Ring[_next] = sample;
            _next = (_next + 1) % Capacity;
            if (_len < Capacity) _len++;
        }
    }

    /// <summary>Copies the retained samples, oldest first, with the effective interval.</summary>
    internal static (MetricSample[] Samples, int Interval) Snapshot()
    {
        lock (Gate)
        {
            var samples = new MetricSample[_len];
            var start = (_next - _len + Capacity) % Capacity;
            for (var i = 0; i < _len; i++)
                samples[i] = Ring[(start + i) % Capacity];
            return (samples, _interval);
        }
    }

    // Detaches a running loop, clears the buffer and lets tests drive the tools with synthetic
    // samples, so nothing depends on wall time. The recorder counts as started unless the test
    // exercises Start itself, so no lazily started real sampler interferes.
    internal static void ResetForTests(int interval = DefaultInterval, bool started = true)
    {
        Task? loop;
        lock (Gate)
        {
            _stop?.Cancel();
            _stop = null;
            loop = _loop;
            _loop = null;
        }
        // Let a tick that is mid-sample finish before the buffer is cleared.
        loop?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        lock (Gate)
        {
            Array.Clear(Ring);
            _len = 0;
            _next = 0;
            _interval = interval;
            _started = started;
        }
    }

    // ─── Series helpers ──────────────────────────────────────────────────────────

    private readonly record struct HistoryPoint(long Ts, double? V);

    private sealed record MetricDef(
        string Name,
        string Kind, // "gauge" (sampled) or "per_interval" (for the interval ending at the sample)
        string Unit,
        string Desc,
        Func<MetricSample, bool> Present, // the runtime/platform can measure it
        Func<int, MetricSample[], double?> At); // value of sample i (null = no value)

    private static Func<int, MetricSample[], double?> Sampled(Func<MetricSample, double?> get) =>
        (_, samples) => get(samples[_]);

    // The very first sample has no predecessor and therefore no interval value.
    private static Func<int, MetricSample[], double?> SincePrevious(Func<MetricSample, MetricSample, double?> f) =>
        (i, samples) => i == 0 ? null : f(samples[i - 1], samples[i]);

    // Turns a cumulative counter into a rate over the interval.
    private static Func<int, MetricSample[], double?> PerSecond(Func<MetricSample, double?> counter) =>
        SincePrevious((prev, cur) =>
        {
            var a = counter(prev);
            var b = counter(cur);
            var secs = (cur.Ts - prev.Ts) / 1000.0;
            if (a == null || b == null || secs <= 0) return null;
            return Math.Max(0, b.Value - a.Value) / secs;
        });

    private static Func<MetricSample, bool> Has(Func<MetricSample, double?> get) => s => get(s) != null;

    // Every metric the tools accept, in reporting order. The first thirteen names are the
    // cross-port contract (see AGENTS.md); entries after them are .NET-specific.
    private static readonly MetricDef[] Defs =
    [
        new("rss_bytes", "gauge", "bytes",
            "Resident set size of the process (Process.WorkingSet64)",
            Has(s => s.RssBytes), Sampled(s => s.RssBytes)),
        new("heap_used_bytes", "gauge", "bytes",
            "Bytes allocated on the managed heap (GC.GetTotalMemory)",
            Has(s => s.HeapUsedBytes), Sampled(s => s.HeapUsedBytes)),
        new("cpu_percent", "per_interval", "percent_of_one_core",
            "Process CPU time (user+system) over the interval as a percent of one core; 100 = one full core, can exceed 100",
            Has(s => s.CpuSecondsTotal), Sampled(s => s.CpuPercent)),
        new("thread_count", "gauge", "count",
            "OS threads of the process (Process.Threads.Count)",
            Has(s => s.ThreadCount), Sampled(s => s.ThreadCount)),
        new("open_fds", "gauge", "count",
            "Open file descriptors (Linux procfs; null on other platforms)",
            Has(s => s.OpenFds), Sampled(s => s.OpenFds)),
        new("active_requests", "gauge", "count",
            "HTTP requests in flight at the sample; only requests wrapped with HttpRequestTracker.BeginRequest are tracked",
            Has(s => s.ActiveRequests), Sampled(s => s.ActiveRequests)),
        new("request_rate", "per_interval", "per_second",
            "HTTP requests recorded by the tracker per second over the interval",
            Has(s => s.RequestCount), PerSecond(s => s.RequestCount)),
        new("request_latency_ms", "per_interval", "ms",
            "Average duration of the requests completed over the interval; null when no request completed",
            Has(s => s.RequestMsTotal), SincePrevious((prev, cur) =>
            {
                var countA = prev.RequestCount;
                var countB = cur.RequestCount;
                if (countA == null || countB == null || cur.RequestMsTotal == null || prev.RequestMsTotal == null) return null;
                var n = countB.Value - countA.Value;
                if (n <= 0) return null;
                return (cur.RequestMsTotal.Value - prev.RequestMsTotal.Value) / n;
            })),
        new("response_5xx_rate", "per_interval", "per_second",
            "5xx responses recorded by the tracker per second over the interval",
            Has(s => s.Response5xx), PerSecond(s => s.Response5xx)),
        new("response_4xx_rate", "per_interval", "per_second",
            "4xx responses recorded by the tracker per second over the interval",
            Has(s => s.Response4xx), PerSecond(s => s.Response4xx)),
        new("error_rate", "per_interval", "per_second",
            "Errors captured by ErrorTracker.RecordError per second over the interval (not 5xx)",
            Has(s => s.ErrorCount), PerSecond(s => s.ErrorCount)),
        new("gc_pause_ms", "per_interval", "ms",
            "Total GC pause time during the interval (approximate on .NET: derived from the runtime's cumulative pause percentage when a GC completes)",
            Has(s => s.GcPauseMsTotal), SincePrevious((prev, cur) =>
                prev.GcPauseMsTotal == null || cur.GcPauseMsTotal == null
                    ? null
                    : Math.Max(0, cur.GcPauseMsTotal.Value - prev.GcPauseMsTotal.Value))),
        new("gc_count", "gauge", "count",
            "GC cycles completed since the agent was mounted (cumulative)",
            Has(s => s.GcCount), Sampled(s => s.GcCount)),
        new("threadpool_queue_length", "gauge", "count",
            "Work items waiting for a thread-pool worker (ThreadPool.PendingWorkItemCount; .NET-specific)",
            Has(s => s.ThreadPoolQueueLength), Sampled(s => s.ThreadPoolQueueLength)),
        new("handle_count", "gauge", "count",
            "OS handles held by the process (Process.HandleCount: Windows handles, Linux file descriptors; null on macOS where the runtime reports none; .NET-specific)",
            Has(s => s.HandleCount), Sampled(s => s.HandleCount)),
    ];

    private static MetricDef? FindDef(string name)
    {
        foreach (var def in Defs)
            if (def.Name == name) return def;
        return null;
    }

    /// <summary>Every sampled metric: name, kind, unit and description, in the order they are defined.</summary>
    internal static IReadOnlyList<(string Name, string Kind, string Unit, string Description)> Definitions() =>
        Defs.Select(d => (d.Name, d.Kind, d.Unit, d.Desc)).ToList();

    /// <summary>
    /// The current value of the sampled metric <paramref name="name"/>: the newest sample's value (a
    /// per-interval metric gives its last complete interval), null when there is no sample yet, and null
    /// altogether when the flight recorder does not sample a metric of that name.
    /// </summary>
    internal static (string Kind, string Unit, string Description, double? Value, DateTimeOffset? SampledAt)? CurrentValue(string name)
    {
        var def = Defs.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
        if (def == null) return null;
        var (samples, _) = Snapshot();
        if (samples.Length == 0) return (def.Kind, def.Unit, def.Desc, null, null);
        var i = samples.Length - 1;
        return (def.Kind, def.Unit, def.Desc, Round4(def.At(i, samples)), DateTimeOffset.FromUnixTimeMilliseconds(samples[i].Ts));
    }

    internal static string MetricNames() => string.Join(", ", Defs.Select(d => d.Name));

    private static List<HistoryPoint> SeriesOf(MetricDef def, MetricSample[] samples)
    {
        var pts = new List<HistoryPoint>(samples.Length);
        for (var i = 0; i < samples.Length; i++)
        {
            var v = def.At(i, samples);
            // A per-interval metric has no value before the second sample; only a platform gap
            // leaves a null inside a series.
            if (i == 0 && def.Kind == "per_interval") continue;
            pts.Add(new HistoryPoint(samples[i].Ts, v));
        }
        return pts;
    }

    private static List<HistoryPoint> WindowOf(List<HistoryPoint> pts, long cutoff) =>
        pts.Where(p => p.Ts >= cutoff).ToList();

    private static List<double> ValuesOf(List<HistoryPoint> pts) =>
        pts.Where(p => p.V != null).Select(p => p.V!.Value).ToList();

    // Averages the points into at most maxPoints time buckets so the model never receives more
    // than a few hundred numbers. A bucket without any value keeps its place on the time axis
    // with a null.
    private static List<HistoryPoint> Downsample(List<HistoryPoint> pts, int maxPoints)
    {
        if (pts.Count <= maxPoints) return pts;
        var output = new List<HistoryPoint>(maxPoints);
        var t0 = pts[0].Ts;
        var t1 = pts[^1].Ts;
        var span = (double)(t1 - t0) + 1;
        var i = 0;
        for (var b = 0; b < maxPoints && i < pts.Count; b++)
        {
            var end = t0 + (long)(span * (b + 1) / maxPoints);
            var first = pts[i];
            double sum = 0;
            var n = 0;
            while (i < pts.Count && pts[i].Ts < end)
            {
                if (pts[i].V != null)
                {
                    sum += pts[i].V!.Value;
                    n++;
                }
                i++;
            }
            output.Add(n > 0 ? new HistoryPoint(first.Ts, sum / n) : new HistoryPoint(first.Ts, null));
        }
        return output;
    }

    // A value that is not finite (NaN from a 0/0 somewhere upstream) is reported as missing.
    internal static double? Round4(double? v) =>
        v == null || !double.IsFinite(v.Value) ? null : Math.Round(v.Value, 4, MidpointRounding.AwayFromZero);

    private static double Mean(List<double> vals)
    {
        double sum = 0;
        foreach (var v in vals) sum += v;
        return vals.Count == 0 ? 0 : sum / vals.Count;
    }

    // Describes a series. The trend compares the average of the first third of the window with
    // the average of the last third: "rising" or "falling" once they differ by at least
    // TrendThresholdPercent percent, "flat" otherwise, "unknown" without any value. A metric
    // that leaves zero is reported as rising without a change percent.
    private static Dictionary<string, object?> Summarize(List<double> vals)
    {
        var summary = new Dictionary<string, object?>();
        var n = vals.Count;
        if (n == 0)
        {
            summary["trend"] = "unknown";
            return summary;
        }
        double min = vals[0], max = vals[0];
        foreach (var v in vals)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }

        var k = n / 3;
        double first = vals[0], last = vals[n - 1];
        if (k > 0)
        {
            first = Mean(vals.GetRange(0, k));
            last = Mean(vals.GetRange(n - k, k));
        }
        double? change = null;
        string trend;
        string? note = null;
        if (first == 0 && last == 0)
        {
            change = 0.0;
            trend = "flat";
        }
        else if (first == 0)
        {
            trend = "rising";
            note = "was zero at the start of the window";
        }
        else
        {
            var percent = (last - first) / Math.Abs(first) * 100;
            change = Round4(percent);
            trend = percent >= TrendThresholdPercent ? "rising"
                : percent <= -TrendThresholdPercent ? "falling"
                : "flat";
        }

        summary["first"] = Round4(vals[0]);
        summary["last"] = Round4(vals[n - 1]);
        summary["min"] = Round4(min);
        summary["max"] = Round4(max);
        summary["avg"] = Round4(Mean(vals));
        summary["change_percent"] = change;
        summary["trend"] = trend;
        if (note != null) summary["note"] = note;
        return summary;
    }

    // Resolves the requested window (minutes) against the retention.
    private static double HistoryWindow(double lastMinutes, int interval)
    {
        var retentionMin = interval * (double)Capacity / 60;
        var window = lastMinutes > 0 ? lastMinutes : DefaultWindowMinutes;
        if (window > MaxWindowMinutes) window = MaxWindowMinutes;
        if (window > retentionMin) window = retentionMin;
        return window;
    }

    private static List<object?[]> PointsJson(List<HistoryPoint> pts) =>
        pts.Select(p => new object?[] { p.Ts, Round4(p.V) }).ToList();

    private static bool WasEverMeasured(MetricDef def, MetricSample[] samples) =>
        samples.Any(def.Present);

    private static string NoSamplesMessage =>
        "No metric samples yet: the flight recorder takes its first sample when the agent is mounted and then every sampling_interval_seconds.";

    private const string DisabledError = "metric history is disabled: " + IntervalEnvName + "=0";

    // Warns while the buffer still starts at the agent's mount: JIT, connection pools and
    // caches warming up dominate the first minutes.
    private static string? YoungHistoryNote(MetricSample[] samples, long now)
    {
        if (samples.Length == 0) return null;
        var age = (now - samples[0].Ts) / 1000.0;
        if (age >= YoungHistorySeconds) return null;
        return $"history covers only {age:F0} s since the agent was mounted: start-up effects can dominate trends";
    }

    // ─── Tools (read-only; plain result objects, never exceptions) ───────────────

    internal static Dictionary<string, object?> History(string? metric, double lastMinutes, int maxPoints)
    {
        EnsureStarted();
        if (string.IsNullOrEmpty(metric))
            return new Dictionary<string, object?> { ["error"] = "metric is required; one of: " + MetricNames() };
        var def = FindDef(metric);
        if (def == null)
            return new Dictionary<string, object?> { ["error"] = $"unknown metric \"{metric}\"; one of: " + MetricNames() };

        var (samples, interval) = Snapshot();
        var window = HistoryWindow(lastMinutes, interval);
        var result = new Dictionary<string, object?>
        {
            ["metric"] = def.Name,
            ["kind"] = def.Kind,
            ["unit"] = def.Unit,
            ["description"] = def.Desc,
            ["window_minutes"] = Round4(window),
            ["sampling_interval_seconds"] = interval,
            ["retention_minutes"] = Round4(interval * (double)Capacity / 60),
            ["total_samples"] = samples.Length,
        };
        if (interval == 0)
        {
            result["error"] = DisabledError;
            return result;
        }
        if (samples.Length == 0)
        {
            result["message"] = NoSamplesMessage;
            result["sample_count"] = 0;
            result["points"] = new List<object?[]>();
            result["summary"] = Summarize([]);
            return result;
        }

        var now = Clock();
        var cutoff = now - (long)(window * 60000);
        var pts = WindowOf(SeriesOf(def, samples), cutoff);
        var vals = ValuesOf(pts);
        if (maxPoints < 1) maxPoints = DefaultPoints;
        else if (maxPoints > MaxPoints) maxPoints = MaxPoints;

        result["sample_count"] = pts.Count;
        result["latest_sample_age_seconds"] = Round4((now - samples[^1].Ts) / 1000.0);
        result["points"] = PointsJson(Downsample(pts, maxPoints));
        result["summary"] = Summarize(vals);

        var available = WasEverMeasured(def, samples);
        result["available"] = available;
        var notes = new List<string>();
        if (!available)
        {
            result["message"] = def.Name + " is not available on this platform or runtime";
        }
        else if (vals.Count == 0)
        {
            notes.Add("no value in the window: " + def.Desc);
        }
        else if (vals.Count < 3)
        {
            notes.Add($"only {vals.Count} sample(s) in the window: trends become meaningful after a few minutes");
        }
        if (YoungHistoryNote(samples, now) is { } young) notes.Add(young);
        if (notes.Count > 0) result["note"] = string.Join("; ", notes);
        return result;
    }

    internal static Dictionary<string, object?> Trends(double lastMinutes)
    {
        EnsureStarted();
        var (samples, interval) = Snapshot();
        var window = HistoryWindow(lastMinutes, interval);
        var result = new Dictionary<string, object?>
        {
            ["window_minutes"] = Round4(window),
            ["sampling_interval_seconds"] = interval,
            ["retention_minutes"] = Round4(interval * (double)Capacity / 60),
            ["total_samples"] = samples.Length,
            ["trend_threshold_percent"] = TrendThresholdPercent,
            ["trends"] = new List<object>(),
        };
        if (interval == 0)
        {
            result["error"] = DisabledError;
            return result;
        }
        if (samples.Length == 0)
        {
            result["message"] = NoSamplesMessage;
            result["sample_count"] = 0;
            return result;
        }

        var now = Clock();
        var cutoff = now - (long)(window * 60000);
        var inWindow = samples.Count(s => s.Ts >= cutoff);
        result["sample_count"] = inWindow;
        result["latest_sample_age_seconds"] = Round4((now - samples[^1].Ts) / 1000.0);

        var rows = new List<(double Key, string Name, Dictionary<string, object?> Row)>();
        var unavailable = new List<string>();
        foreach (var def in Defs)
        {
            if (!WasEverMeasured(def, samples))
            {
                unavailable.Add(def.Name);
                continue;
            }
            var vals = ValuesOf(WindowOf(SeriesOf(def, samples), cutoff));
            var row = new Dictionary<string, object?>
            {
                ["metric"] = def.Name,
                ["kind"] = def.Kind,
                ["unit"] = def.Unit,
                ["description"] = def.Desc,
            };
            if (vals.Count > 0) row["current"] = Round4(vals[^1]);
            var summary = Summarize(vals);
            foreach (var (key, value) in summary) row[key] = value;
            rows.Add((SortKey(summary), def.Name, row));
        }
        // Most changed first; a metric rising from zero counts as a 100% change.
        rows.Sort((a, b) => a.Key != b.Key ? b.Key.CompareTo(a.Key) : string.CompareOrdinal(a.Name, b.Name));
        result["trends"] = rows.Select(r => (object)r.Row).ToList();
        if (unavailable.Count > 0) result["unavailable_metrics"] = unavailable;

        var notes = new List<string>();
        if (inWindow < 3)
            notes.Add($"only {inWindow} sample(s) in the window: trends become meaningful after a few minutes");
        if (YoungHistoryNote(samples, now) is { } young) notes.Add(young);
        if (notes.Count > 0) result["note"] = string.Join("; ", notes);
        return result;
    }

    private static double SortKey(Dictionary<string, object?> summary)
    {
        if (summary.TryGetValue("change_percent", out var change) && change is double percent) return Math.Abs(percent);
        return Equals(summary["trend"], "rising") ? 100 : 0; // left zero during the window
    }

    // ─── Collector ───────────────────────────────────────────────────────────────

    // The Process object is kept for the lifetime of the process: every tick refreshes its
    // cached values instead of opening a new handle.
    private static Process? _process;
    private static bool _collectorValid;
    private static long _collectorTs;
    private static double _collectorCpuSeconds;
    private static int _gcBaseline = -1;

    // A platform value that cannot be read cheaply (or at all) is null, never an exception.
    private static double? TryRead(Func<double> read)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static double? NonZero(double? v) => v is > 0 ? v : null;

    private static double? OpenFdCount()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return Directory.EnumerateFileSystemEntries("/proc/self/fd").Count();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Cumulative GC pause time. No supported runtime exposes a total pause counter
    // (GC.GetTotalPausedTime does not exist on .NET 8-11); what the runtime publishes is the
    // pause percentage of the elapsed process time, a running counter updated when a GC ends.
    // That percentage is converted to ms with the process uptime and kept until the next GC
    // completes, so an interval without a GC reports no pause instead of a creeping estimate.
    private static bool _gcPauseValid;
    private static long _gcPauseIndex;
    private static double _gcPauseMsTotal;

    private static double TotalGcPauseMs(Process? proc)
    {
        var info = GC.GetGCMemoryInfo();
        if (_gcPauseValid && info.Index == _gcPauseIndex) return _gcPauseMsTotal;
        if (proc == null) throw new InvalidOperationException("process start time unavailable");
        var uptimeMs = (DateTimeOffset.UtcNow - proc.StartTime).TotalMilliseconds;
        if (uptimeMs <= 0) throw new InvalidOperationException("process uptime not measurable yet");
        _gcPauseValid = true;
        _gcPauseIndex = info.Index;
        _gcPauseMsTotal = Math.Max(0, info.PauseTimePercentage) / 100 * uptimeMs;
        return _gcPauseMsTotal;
    }

    internal static MetricSample CollectSample()
    {
        var s = new MetricSample { Ts = Clock() };

        Process? proc = null;
        try
        {
            proc = _process ??= Process.GetCurrentProcess();
            proc.Refresh(); // working set, CPU time, threads and handles are re-read from the OS
        }
        catch (Exception)
        {
            // fall through: every process value below stays null
        }

        s.RssBytes = proc == null ? null : TryRead(() => (double)proc.WorkingSet64);
        s.HeapUsedBytes = TryRead(() => GC.GetTotalMemory(false));
        s.GcPauseMsTotal = TryRead(() => TotalGcPauseMs(proc));

        var cpu = proc == null ? null : TryRead(() => proc.TotalProcessorTime.TotalSeconds);
        s.CpuSecondsTotal = cpu;
        if (cpu != null && _collectorValid)
        {
            var secs = (s.Ts - _collectorTs) / 1000.0;
            if (secs > 0) s.CpuPercent = Math.Max(0, cpu.Value - _collectorCpuSeconds) / secs * 100;
        }
        s.ThreadCount = proc == null ? null : TryRead(() => proc.Threads.Count);
        // 0 means the runtime could not count handles (macOS reports none): not measurable.
        s.HandleCount = proc == null ? null : NonZero(TryRead(() => proc.HandleCount));
        s.OpenFds = OpenFdCount();
        s.ActiveRequests = HttpRequestTracker.ActiveCount;

        // Collection counts are monotonic for the life of the process: the first sample
        // fixes the baseline so gc_count counts cycles since the agent was mounted.
        var cycles = 0;
        for (var gen = 0; gen <= GC.MaxGeneration; gen++) cycles += GC.CollectionCount(gen);
        if (_gcBaseline < 0) _gcBaseline = cycles;
        s.GcCount = Math.Max(0, cycles - _gcBaseline);

        var totals = HttpRequestTracker.Totals;
        s.RequestCount = totals.Count;
        s.RequestMsTotal = totals.DurationMs;
        s.Response5xx = totals.Status5xx;
        s.Response4xx = totals.Status4xx;
        s.ErrorCount = ErrorTracker.TotalErrors;
        s.ThreadPoolQueueLength = TryRead(() => ThreadPool.PendingWorkItemCount);

        _collectorValid = true;
        _collectorTs = s.Ts;
        _collectorCpuSeconds = cpu ?? 0;
        return s;
    }
}

/// <summary>
/// Starts the flight recorder with the host (<see cref="MetricHistory.Start"/>); the first
/// start wins, so a second host in the same process changes nothing. Shutdown (StopAsync, or
/// the host's disposal) stops the sampling loop, which never keeps the process alive. Nothing
/// runs while the agent is disabled.
/// </summary>
public sealed class MetricSamplerService : IHostedService, IDisposable
{
    private readonly AgentConfig _config;

    public MetricSamplerService(AgentConfig config) => _config = config;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_config.Enabled) MetricHistory.Start(_config.MetricsIntervalSeconds);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        MetricHistory.Stop();
        return Task.CompletedTask;
    }

    public void Dispose() => MetricHistory.Stop();
}
