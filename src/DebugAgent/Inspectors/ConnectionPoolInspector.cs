using System.Collections.Concurrent;

namespace DebugAgents;

/// <summary>
/// Counters of one connection pool, as the driver or the host reports them; null where unknown.
/// </summary>
public sealed record ConnectionPoolSnapshot(
    int? Total = null,
    int? Idle = null,
    int? Active = null,
    int? Waiting = null,
    int? Max = null,
    int? WaitCount = null,
    int? TimeoutCount = null);

/// <summary>
/// Connection pool inspector (M8 contracts `detect_pool_leaks` and `get_pool_wait_stats`). ADO.NET exposes no
/// pool counters of its own, so the host registers its pools, optionally with a snapshot of the driver's
/// counters, and times acquisitions and checkouts through this class. Nothing is invented: a pool without
/// a snapshot reports no driver counters, a pool without timed acquisitions reports no wait figures.
/// </summary>
public static class ConnectionPoolInspector
{
    private const int MaxSamples = 1000;
    private const int MaxCheckouts = 1000;

    private sealed record Issue(string type, string severity, string message);

    private sealed class Pool
    {
        public string Provider = "";
        public Func<ConnectionPoolSnapshot?>? Snapshot;
        public readonly List<double> Samples = new();
        public int TimedOut;
        public readonly Dictionary<string, DateTimeOffset> Checkouts = new(StringComparer.Ordinal);
        public bool CheckoutsRecorded;
    }

    private static readonly ConcurrentDictionary<string, Pool> Pools = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>
    /// Registers a connection pool for <c>detect_pool_leaks</c> and <c>get_pool_wait_stats</c>:
    /// its provider (Npgsql, SqlClient, MySQL...) and, when the driver can report them, a snapshot of its counters.
    /// </summary>
    public static void RegisterPool(string name, string provider, Func<ConnectionPoolSnapshot?>? snapshot = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var pool = Pools.GetOrAdd(name, _ => new Pool());
        pool.Provider = provider ?? "";
        pool.Snapshot = snapshot;
    }

    /// <summary>Removes a registered pool together with its recorded samples and checkouts.</summary>
    public static void UnregisterPool(string name) => Pools.TryRemove(name, out _);

    /// <summary>
    /// Records one acquisition from the registered pool <paramref name="name"/>: how long the caller waited
    /// for a connection in milliseconds (0 when it got one at once) and whether the attempt timed out.
    /// </summary>
    public static void RecordAcquire(string name, double waitMs, bool timedOut = false)
    {
        if (!Pools.TryGetValue(name, out var pool)) return;
        lock (pool.Samples)
        {
            // A timed-out acquisition has no wait time to report: it counts as a timeout only.
            if (!timedOut)
            {
                pool.Samples.Add(Math.Max(0, waitMs));
                if (pool.Samples.Count > MaxSamples) pool.Samples.RemoveRange(0, pool.Samples.Count - MaxSamples);
            }
            else
            {
                pool.TimedOut++;
            }
        }
    }

    /// <summary>Records that the connection <paramref name="connectionId"/> was taken out of the registered pool.</summary>
    public static void RecordCheckout(string name, string connectionId)
    {
        if (!Pools.TryGetValue(name, out var pool)) return;
        lock (pool.Checkouts)
        {
            pool.CheckoutsRecorded = true;
            pool.Checkouts[connectionId] = DateTimeOffset.UtcNow;
            if (pool.Checkouts.Count > MaxCheckouts)
            {
                var oldest = pool.Checkouts.OrderBy(c => c.Value).First().Key;
                pool.Checkouts.Remove(oldest);
            }
        }
    }

    /// <summary>Records that the connection <paramref name="connectionId"/> went back into the registered pool.</summary>
    public static void RecordReturn(string name, string connectionId)
    {
        if (!Pools.TryGetValue(name, out var pool)) return;
        lock (pool.Checkouts) pool.Checkouts.Remove(connectionId);
    }

    internal static void ResetForTests() => Pools.Clear();

    [DebugTool("get_pool_wait_stats", "How long requests waited for a connection from each registered pool: samples, average, P95, maximum, timeouts, requests waiting (ADO.NET has no pool counters: pools are registered with ConnectionPoolInspector)")]
    public static object GetPoolWaitStats([ToolParam("Only this pool; omitted: every registered pool", Required = false)] string? pool_name = null)
    {
        var pools = Pools
            .Where(p => string.IsNullOrEmpty(pool_name) || p.Key == pool_name)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => WaitEntry(p.Key, p.Value))
            .ToList();

        return new Dictionary<string, object?>
        {
            ["pool_count"] = pools.Count,
            ["pools"] = pools,
            ["message"] = pools.Count == 0 ? RegistrationHint("time acquisitions with RecordAcquire(poolName, waitMs)") : null,
        };
    }

    private static string RegistrationHint(string what) =>
        $"No connection pool registered: register one with ConnectionPoolInspector.RegisterPool(name, provider, snapshot) and {what}.";

    // ── get_pool_details ────────────────────────────────────────────────────────────────
    //
    // The other ports read pool size, in-use, idle and waiting counters from the driver. ADO.NET has no
    // such API, so a pool answers these from the snapshot its registration provides (Npgsql, SqlClient and
    // MySQL expose their counters through provider-specific types the host knows) and from the acquisitions
    // timed through RecordAcquire; a pool without either says so instead of inventing numbers.

    [DebugTool("get_pool_details",
        "Size, in use, idle and waiting connections per registered pool (from the driver snapshot the host registered), with wait count, total and average wait "
        + "and timeouts from RecordAcquire; utilization and idle percentages against the maximum. ADO.NET has no pool counters: pools are registered with ConnectionPoolInspector.")]
    public static object GetPoolDetails([ToolParam("Only this pool; omitted: every registered pool", Required = false)] string? pool_name = null)
    {
        var pools = Pools
            .Where(p => string.IsNullOrEmpty(pool_name) || p.Key == pool_name)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => DetailEntry(p.Key, p.Value))
            .ToList();

        var unknownName = !string.IsNullOrEmpty(pool_name) && pools.Count == 0 && !Pools.IsEmpty;
        return new Dictionary<string, object?>
        {
            ["count"] = pools.Count,
            ["pools"] = pools,
            ["message"] = pools.Count == 0 ? RegistrationHint("pass a snapshot for the driver's counters and time acquisitions with RecordAcquire(poolName, waitMs)") : null,
            ["error"] = unknownName ? $"No pool named '{pool_name}'" : null,
            ["available"] = unknownName ? Pools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() : null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["registered_pool_count"] = Pools.Count,
                ["pools_with_snapshot"] = pools.Count(p => (bool)((Dictionary<string, object?>)p)["has_snapshot"]!),
                ["pools_with_timed_acquisitions"] = pools.Count(p => (bool)((Dictionary<string, object?>)p)["has_timed_acquisitions"]!),
                ["note"] = "ADO.NET exposes no pool counters of its own: size, in use, idle and waiting come from the snapshot the host registered with RegisterPool(name, provider, snapshot); "
                    + "wait figures come from RecordAcquire. max_idle_closed and max_lifetime_closed are null: no ADO.NET provider reports them through a common API.",
            },
        };
    }

    private static object DetailEntry(string name, Pool pool)
    {
        List<double> samples;
        int timedOut;
        int checkouts;
        bool checkoutsRecorded;
        lock (pool.Samples) { samples = pool.Samples.ToList(); timedOut = pool.TimedOut; }
        lock (pool.Checkouts) { checkouts = pool.Checkouts.Count; checkoutsRecorded = pool.CheckoutsRecorded; }
        var (snapshot, snapshotDisposed) = SafeSnapshot(pool);

        int? max = snapshot?.Max;
        int? open = snapshot?.Total;
        int? inUse = snapshot?.Active ?? (checkoutsRecorded ? checkouts : null);
        int? idle = snapshot?.Idle;
        int? waiting = snapshot?.Waiting;
        var measured = samples.Count > 0;
        string? message = null;
        if (snapshotDisposed)
            message = "Pool snapshot target is unavailable (disposed); driver counters could not be read.";
        else if (snapshot == null && !measured)
            message = "No driver snapshot and no timed acquisition for this pool: pass a snapshot to RegisterPool and time acquisitions with RecordAcquire.";

        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["provider"] = pool.Provider,
            ["max_open_connections"] = max,
            ["open_connections"] = open,
            // Without a snapshot, the connections timed out of the pool and not yet returned are the in-use count.
            ["in_use"] = inUse,
            ["in_use_source"] = snapshot?.Active != null ? "snapshot" : (checkoutsRecorded ? "RecordCheckout" : null),
            ["idle"] = idle,
            ["waiting"] = waiting,
            ["wait_count"] = snapshot?.WaitCount ?? (measured || timedOut > 0 ? samples.Count + timedOut : null),
            ["wait_duration_ms"] = measured ? Math.Round(samples.Sum(), 2) : null,
            ["avg_wait_ms"] = measured ? Math.Round(samples.Average(), 2) : null,
            ["p95_wait_ms"] = samples.Count >= 20 ? Math.Round(Percentile(samples, 95), 2) : null,
            ["max_wait_ms"] = measured ? Math.Round(samples.Max(), 2) : null,
            ["timeout_count"] = snapshot?.TimeoutCount ?? (measured || timedOut > 0 ? timedOut : null),
            ["max_idle_closed"] = null,
            ["max_lifetime_closed"] = null,
            ["utilization_pct"] = max is > 0 && inUse != null ? Math.Round(100.0 * inUse.Value / max.Value, 1) : null,
            ["idle_pct"] = max is > 0 && idle != null ? Math.Round(100.0 * idle.Value / max.Value, 1) : null,
            ["sample_count"] = samples.Count,
            ["checkouts_in_use"] = checkoutsRecorded ? checkouts : null,
            ["has_snapshot"] = snapshot != null,
            ["has_timed_acquisitions"] = measured,
            ["message"] = message,
        };
    }

    private static object WaitEntry(string name, Pool pool)
    {
        List<double> samples;
        int timedOut;
        lock (pool.Samples) { samples = pool.Samples.ToList(); timedOut = pool.TimedOut; }
        var (snapshot, snapshotDisposed) = SafeSnapshot(pool);

        var measured = samples.Count > 0;
        string? message = null;
        if (snapshotDisposed)
        {
            message = "Pool snapshot target is unavailable (disposed); driver counters could not be read.";
        }
        else if (!measured)
        {
            message = "No acquisition timed for this pool: time them with ConnectionPoolInspector.RecordAcquire(poolName, waitMs).";
        }
        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["sample_count"] = samples.Count,
            ["wait_count"] = snapshot?.WaitCount,
            ["avg_wait_ms"] = measured ? Math.Round(samples.Average(), 2) : null,
            ["min_wait_ms"] = measured ? Math.Round(samples.Min(), 2) : null,
            ["max_wait_ms"] = measured ? Math.Round(samples.Max(), 2) : null,
            ["p95_wait_ms"] = samples.Count >= 20 ? Math.Round(Percentile(samples, 95), 2) : null,
            ["timeout_count"] = snapshot?.TimeoutCount ?? (measured || timedOut > 0 ? timedOut : (int?)null),
            ["threads_waiting"] = snapshot?.Waiting,
            ["estimated"] = false,
            ["message"] = message,
            ["provider"] = pool.Provider,
            ["instrumentation"] = measured ? "RecordAcquire" : snapshot != null ? "snapshot" : null,
        };
    }

    [DebugTool("detect_pool_leaks", "Heuristic leak check of each registered connection pool: connections held longer than threshold_seconds, a pool at capacity with requests waiting, no idle connections (pools are registered with ConnectionPoolInspector)")]
    public static object DetectPoolLeaks(
        [ToolParam("Only this pool; omitted: every registered pool", Required = false)] string? pool_name = null,
        [ToolParam("How long a connection may be checked out before it counts as long held (seconds, default 30)", Required = false)] double threshold_seconds = 30)
    {
        // A negative or non-numeric threshold means the default; 0 counts every open checkout as long held.
        var threshold = double.IsNaN(threshold_seconds) || threshold_seconds < 0 ? 30 : threshold_seconds;
        var now = DateTimeOffset.UtcNow;
        var pools = Pools
            .Where(p => string.IsNullOrEmpty(pool_name) || p.Key == pool_name)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => LeakEntry(p.Key, p.Value, threshold, now))
            .ToList();

        return new Dictionary<string, object?>
        {
            ["leak_detected"] = pools.Any(p => (bool)((Dictionary<string, object?>)p)["leak_detected"]!),
            ["threshold_seconds"] = threshold,
            ["pools"] = pools,
            ["message"] = pools.Count == 0 ? RegistrationHint("record checkouts with RecordCheckout(poolName, connectionId) and RecordReturn") : null,
        };
    }

    private static Dictionary<string, object?> LeakEntry(string name, Pool pool, double thresholdSeconds, DateTimeOffset now)
    {
        List<(string Id, DateTimeOffset Since)> held;
        lock (pool.Checkouts) held = pool.Checkouts.Select(c => (c.Key, c.Value)).ToList();
        var (snapshot, snapshotDisposed) = SafeSnapshot(pool);

        var issues = new List<Issue>();
        var longHeld = held.Where(h => (now - h.Since).TotalSeconds >= thresholdSeconds)
            .Select(h => new { held_seconds = Math.Round((now - h.Since).TotalSeconds, 1), thread = (string?)null })
            .ToList();
        if (longHeld.Count > 0)
            issues.Add(new Issue("long_held", longHeld.Count >= 3 ? "critical" : "warning", $"{longHeld.Count} connection(s) checked out for {thresholdSeconds} s or longer and not returned."));
        if (snapshot is { Active: not null, Max: not null and > 0 } s)
        {
            if (s.Active >= s.Max && (s.Waiting ?? 0) > 0)
                issues.Add(new Issue("pool_exhausted", "critical", "Every connection of the pool is in use and requests are waiting."));
            else if (s.Active >= s.Max * 0.9)
                issues.Add(new Issue("near_capacity", "warning", $"{s.Active} of {s.Max} connections are in use."));
            if ((s.Waiting ?? 0) > 0)
                issues.Add(new Issue("wait_queue_growing", s.Waiting > 5 ? "critical" : "warning", $"{s.Waiting} request(s) are waiting for a connection."));
            if (s.Idle == 0 && (s.Total ?? 0) < s.Max)
                issues.Add(new Issue("no_idle_connections", "warning", "No idle connection although the pool is below its maximum."));
        }

        var leak = longHeld.Count > 0 || issues.Any(i => i.type == "pool_exhausted");
        var risk = leak ? "high" : issues.Count > 0 ? "elevated" : "none";

        return new Dictionary<string, object?>
        {
            ["name"] = name,
            ["leak_detected"] = leak,
            ["risk_level"] = risk,
            ["issues"] = issues,
            ["long_held_connections"] = pool.CheckoutsRecorded ? longHeld : null,
            ["stats"] = snapshot == null ? null : new Dictionary<string, object?>
            {
                ["total"] = snapshot.Total, ["idle"] = snapshot.Idle, ["active"] = snapshot.Active,
                ["waiting"] = snapshot.Waiting, ["max"] = snapshot.Max,
            },
            ["provider"] = pool.Provider,
            ["note"] = snapshotDisposed
                ? "Pool snapshot target is unavailable (disposed); driver counters could not be read. Hold times reflect recorded checkouts only."
                : "Hold times are known only for checkouts recorded with ConnectionPoolInspector.RecordCheckout and RecordReturn; driver counters come from the snapshot given to RegisterPool.",
        };
    }

    private static (ConnectionPoolSnapshot? Snapshot, bool Disposed) SafeSnapshot(Pool pool)
    {
        if (pool.Snapshot == null) return (null, false);
        try { return (pool.Snapshot(), false); }
        catch (ObjectDisposedException) { return (null, true); }
        catch { return (null, false); }
    }

    // Nearest-rank percentile of a sorted-able sample list.
    private static double Percentile(List<double> samples, int percent)
    {
        var sorted = samples.OrderBy(v => v).ToList();
        var rank = (int)Math.Ceiling(percent / 100.0 * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }
}
