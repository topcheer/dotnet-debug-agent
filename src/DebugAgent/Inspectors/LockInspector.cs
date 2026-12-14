using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace DebugAgents;

/// <summary>
/// Lock and contention inspector — thread pool starvation, lock contention, async state.
/// </summary>
public static class LockInspector
{
    private static long _contentionCount;
    private static DateTimeOffset _contentionSince = DateTimeOffset.UtcNow;

    /// <summary>Increment internal contention counter (call from monitoring hooks).</summary>
    public static void RecordContention() => Interlocked.Increment(ref _contentionCount);

    [DebugTool("get_thread_pool_starvation", "Detect thread pool starvation: available IO/worker threads vs thresholds")]
    public static object GetThreadPoolStarvation()
    {
        ThreadPool.GetAvailableThreads(out int availWorker, out int availCompletion);
        ThreadPool.GetMinThreads(out int minWorker, out int minCompletion);
        ThreadPool.GetMaxThreads(out int maxWorker, out int maxCompletion);

        // ThreadPool has no direct public API for queue length.
        // Use availableWorkers vs maxWorkers as a proxy for saturation.

        double starvationScore = 0;
        if (maxWorker > 0)
        {
            // Higher score = more starved. Score = percentage of max threads in use.
            var inUse = maxWorker - availWorker;
            starvationScore = Math.Round((double)inUse / maxWorker * 100, 1);
        }

        var thresholds = new
        {
            worker_warning_pct = 80,   // >80% workers in use is concerning
            worker_critical_pct = 95,  // >95% is critical
        };

        var workerUsagePct = maxWorker > 0 ? Math.Round((double)(maxWorker - availWorker) / maxWorker * 100, 1) : 0;
        var completionUsagePct = maxCompletion > 0 ? Math.Round((double)(maxCompletion - availCompletion) / maxCompletion * 100, 1) : 0;

        var status = workerUsagePct > thresholds.worker_critical_pct ? "CRITICAL"
            : workerUsagePct > thresholds.worker_warning_pct ? "WARNING"
            : "HEALTHY";

        return new
        {
            status,
            available_worker_threads = availWorker,
            available_completion_port_threads = availCompletion,
            max_worker_threads = maxWorker,
            max_completion_port_threads = maxCompletion,
            min_worker_threads = minWorker,
            worker_usage_pct = workerUsagePct,
            completion_usage_pct = completionUsagePct,
            starvation_score = starvationScore,
            thresholds,
        };
    }

    [DebugTool("get_lock_contention", "Get .NET lock contention stats (contentions, current queue length)")]
    public static object GetLockContention()
    {
        // .NET exposes contention via the 'lock-contention' counter in the runtime EventSource.
        // We can't directly read it without an EventListener, so we use what's available:
        // - Our own contention tracker (if wired up)
        // - ThreadPool queue length estimation

        ThreadPool.GetAvailableThreads(out int availWorker, out int availIo);
        ThreadPool.GetMaxThreads(out int maxWorker, out _);

        var monitoredContentions = Interlocked.Read(ref _contentionCount);
        var sinceMinutes = Math.Max(0.1, (DateTimeOffset.UtcNow - _contentionSince).TotalMinutes);

        // Try to read .NET runtime counters via reflection on System.Runtime EventSource
        var runtimeInfo = new Dictionary<string, object?>();
        try
        {
            var genSizes = new Dictionary<string, long>();
            var gcInfo = GC.GetGCMemoryInfo();
            var genInfoArr = gcInfo.GenerationInfo;
            for (int gen = 0; gen <= GC.MaxGeneration && gen < genInfoArr.Length; gen++)
                genSizes[$"gen{gen}_heap_size"] = genInfoArr[gen].SizeAfterBytes;
            runtimeInfo["gc_heap_sizes"] = genSizes;
        }
        catch { }

        return new
        {
            monitored_contentions = monitoredContentions,
            contentions_per_minute = Math.Round(monitoredContentions / sinceMinutes, 2),
            monitoring_since = _contentionSince.ToString("o"),
            thread_pool = new
            {
                available_workers = availWorker,
                max_workers = maxWorker,
                in_use = maxWorker - availWorker,
                usage_pct = maxWorker > 0 ? Math.Round((double)(maxWorker - availWorker) / maxWorker * 100, 1) : 0,
            },
            runtime_info = runtimeInfo.Count > 0 ? runtimeInfo : null,
            note = "Lock contention monitoring requires EventListener or dotnet-counters for full accuracy. Call LockInspector.RecordContention() from your code to track contention.",
        };
    }

    [DebugTool("get_async_state", "List pending async operations from the current TaskScheduler")]
    public static object GetAsyncState() => AsyncStateInfo();

    // Shared by get_async_state and the `async` platform key of detect_deadlock.
    private static object AsyncStateInfo()
    {
        var scheduler = TaskScheduler.Current;
        var info = new Dictionary<string, object?>
        {
            ["scheduler_type"] = scheduler?.GetType().Name ?? "Unknown",
            ["scheduler_max_concurrency"] = (object?)null,
        };

        // Try to get maximum concurrency level
        try
        {
            var maxConcurrency = scheduler?.MaximumConcurrencyLevel;
            if (maxConcurrency.HasValue)
                info["scheduler_max_concurrency"] = maxConcurrency.Value;
        }
        catch { }

        // Get SynchronizationContext info
        var syncCtx = SynchronizationContext.Current;
        var asyncState = new List<object>();

        // We can't enumerate all pending Tasks from the scheduler directly,
        // but we can provide scheduling-related diagnostics.

        ThreadPool.GetAvailableThreads(out int availWorker, out int availIo);
        ThreadPool.GetMinThreads(out int minWorker, out _);
        ThreadPool.GetMaxThreads(out int maxWorker, out _);

        return new
        {
            task_scheduler = info,
            synchronization_context = syncCtx?.GetType().Name ?? "None",
            thread_pool = new
            {
                available_workers = availWorker,
                min_workers = minWorker,
                max_workers = maxWorker,
            },
            pending_tasks_estimate = maxWorker - availWorker,
            note = "TaskScheduler does not expose a public pending-task enumeration. The pending_tasks_estimate is based on worker thread utilization.",
        };
    }

    // ── detect_deadlock (M8 contract) ──────────────────────────────────────────────
    //
    // .NET cannot walk another thread's stack in-process (Thread.Suspend and the StackTrace(Thread)
    // constructor throw PlatformNotSupportedException), so the wait graph is built only from what the
    // host registered: the locks it uses, which thread waits for which lock before blocking, and which
    // thread holds which lock. With nothing registered the tool answers `unavailable`.

    private sealed record LockWait(string LockName, DateTimeOffset Since, string ThreadName, Thread Thread);

    private static readonly ConcurrentDictionary<string, object> _registeredLocks = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, LockWait> _waits = new();          // thread id -> the lock it waits for
    private static readonly ConcurrentDictionary<string, (int ThreadId, string ThreadName)> _owners = new(StringComparer.Ordinal); // lock -> holder

    private static string ThreadNameOf(string? threadName) =>
        threadName ?? Thread.CurrentThread.Name ?? $"thread-{Environment.CurrentManagedThreadId}";

    /// <summary>
    /// Registers a lock for <c>detect_deadlock</c>. Waits and ownership can then be recorded for it with
    /// <see cref="RecordWaitStart"/>, <see cref="RecordWaitEnd"/>, <see cref="RecordAcquire"/> and
    /// <see cref="RecordRelease"/>. Returns false when the name is already registered.
    /// </summary>
    public static bool RegisterLock(string name, object lockObject) =>
        !string.IsNullOrWhiteSpace(name) && _registeredLocks.TryAdd(name, lockObject);

    /// <summary>Removes a registered lock together with its recorded ownership.</summary>
    public static void UnregisterLock(string name)
    {
        _registeredLocks.TryRemove(name, out _);
        _owners.TryRemove(name, out _);
    }

    /// <summary>Records that the calling thread is about to wait for the registered lock <paramref name="name"/>.</summary>
    public static void RecordWaitStart(string name, string? threadName = null)
    {
        if (!_registeredLocks.ContainsKey(name)) return;
        _waits[Environment.CurrentManagedThreadId] = new LockWait(name, DateTimeOffset.UtcNow, ThreadNameOf(threadName), Thread.CurrentThread);
    }

    /// <summary>Records that the calling thread stopped waiting for a lock (it got it, timed out or gave up).</summary>
    public static void RecordWaitEnd(string name, string? threadName = null) =>
        _waits.TryRemove(Environment.CurrentManagedThreadId, out _);

    /// <summary>Records that the calling thread holds the registered lock <paramref name="name"/> (its wait, if any, is over).</summary>
    public static void RecordAcquire(string name, string? threadName = null)
    {
        if (!_registeredLocks.ContainsKey(name)) return;
        _waits.TryRemove(Environment.CurrentManagedThreadId, out _);
        _owners[name] = (Environment.CurrentManagedThreadId, ThreadNameOf(threadName));
    }

    /// <summary>Records that the calling thread released the registered lock <paramref name="name"/>.</summary>
    public static void RecordRelease(string name, string? threadName = null) =>
        _owners.TryRemove(name, out _);

    internal static void ResetForTests()
    {
        _registeredLocks.Clear();
        _waits.Clear();
        _owners.Clear();
    }

    private const string DeadlockNote =
        ".NET cannot walk another thread's stack in-process (Thread.Suspend and the StackTrace(Thread) " +
        "constructor throw PlatformNotSupportedException), so stack_trace is empty and the wait graph comes " +
        "only from the locks the host registered with LockInspector.RegisterLock and the waits and ownership " +
        "it recorded with RecordWaitStart, RecordWaitEnd, RecordAcquire and RecordRelease.";

    [DebugTool("detect_deadlock", "Find threads deadlocked on locks from the registered locks and their recorded waits and owners; answers unavailable when nothing is registered")]
    public static object DetectDeadlock()
    {
        var now = DateTimeOffset.UtcNow;
        var waits = _waits.ToArray().OrderBy(w => w.Value.Since).ToArray();
        var owners = _owners.ToArray().ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);

        // Every thread that is part of a cycle: follow waiter -> lock -> holder -> waiter... from each wait.
        var deadlocked = new Dictionary<int, LockWait>();
        var cycles = new List<List<int>>();
        foreach (var (threadId, wait) in waits)
        {
            var path = new List<int>();
            var seen = new HashSet<int>();
            var current = threadId;
            while (seen.Add(current) && _waits.TryGetValue(current, out var currentWait))
            {
                path.Add(current);
                if (!owners.TryGetValue(currentWait.LockName, out var holder)) break;
                if (holder.ThreadId == threadId)
                {
                    // Back where we started: the path is a cycle. The same cycle is found from each of its
                    // threads, so keep it once, by its set of members.
                    var key = CycleKey(path);
                    if (cycles.All(c => CycleKey(c) != key)) cycles.Add(path);
                    foreach (var member in path) deadlocked[member] = _waits[member];
                    break;
                }
                current = holder.ThreadId;
            }
        }

        var detection = _registeredLocks.IsEmpty ? "unavailable" : "heuristic";
        var hasCycle = cycles.Count > 0;
        var blocked = waits.Length;
        var risk = hasCycle ? "high" : blocked > 0 ? "elevated" : "none";

        var recommendation = _registeredLocks.IsEmpty
            ? "No locks registered, so nothing can be looked at: register them with LockInspector.RegisterLock(name, lock) and record waits and ownership with RecordWaitStart, RecordAcquire and RecordRelease."
            : hasCycle
                ? "Deadlock risk detected: review lock ordering and make sure every thread acquires the registered locks in the same order."
                : blocked > 0
                    ? $"{blocked} thread(s) waiting for registered locks but no circular wait was found."
                    : "No deadlock patterns detected.";

        return new Dictionary<string, object?>
        {
            ["deadlock_detected"] = _registeredLocks.IsEmpty ? null : hasCycle,
            ["detection"] = detection,
            ["blocked_thread_count"] = _registeredLocks.IsEmpty ? null : blocked,
            ["deadlocked_threads"] = deadlocked.OrderBy(d => d.Value.Since).Select(d => new
            {
                name = d.Value.ThreadName,
                state = SafeState(d.Value.Thread),
                waiting_on_lock = d.Value.LockName,
                lock_owner = owners.TryGetValue(d.Value.LockName, out var holder) ? holder.ThreadName : null,
                stack_trace = Array.Empty<string>(),
            }).ToList(),
            ["waiting_threads"] = waits.Select(w => new
            {
                thread_id = w.Key,
                thread_name = w.Value.ThreadName,
                waiting_on_lock = w.Value.LockName,
                lock_owner = owners.TryGetValue(w.Value.LockName, out var holder) ? holder.ThreadName : null,
                wait_ms = Math.Round((now - w.Value.Since).TotalMilliseconds, 1),
            }).ToList(),
            ["cycle_count"] = cycles.Count,
            ["risk_level"] = risk,
            ["recommendation"] = recommendation,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["contentions_per_minute"] = ContentionsPerMinute(),
                ["thread_pool"] = ThreadPoolInfo(),
                ["async"] = AsyncStateInfo(),
                ["registered_locks"] = _registeredLocks.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                ["note"] = DeadlockNote,
            },
        };
    }

    private static string CycleKey(List<int> members) => string.Join(",", members.OrderBy(m => m));

    private static string SafeState(Thread thread)
    {
        try { return thread.ThreadState.ToString(); }
        catch { return "Unknown"; }
    }

    private static double ContentionsPerMinute()
    {
        var sinceMinutes = Math.Max(0.1, (DateTimeOffset.UtcNow - _contentionSince).TotalMinutes);
        return Math.Round(Interlocked.Read(ref _contentionCount) / sinceMinutes, 2);
    }

    private static object ThreadPoolInfo()
    {
        ThreadPool.GetAvailableThreads(out var available, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        return new
        {
            available_workers = available,
            max_workers = max,
            in_use = max - available,
            usage_pct = max > 0 ? Math.Round((double)(max - available) / max * 100, 1) : 0,
        };
    }
}
