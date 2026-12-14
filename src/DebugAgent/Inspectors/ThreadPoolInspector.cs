using System.Diagnostics;
using System.Reflection;

namespace DebugAgents;

/// <summary>
/// Thread-pool inspector (M8 step 3 platform tool `get_threadpool_stats`): the thread pool's state as the
/// runtime reports it, read in constant time; nothing is queued, nothing is switched on.
/// </summary>
public static class ThreadPoolInspector
{
    [DebugTool("get_threadpool_stats", "Thread-pool state: worker and I/O completion threads (max, min, available, busy), live threads, queued and completed work items and the queue depth, all read in constant time")]
    public static object GetThreadPoolStats()
    {
        ThreadPool.GetMaxThreads(out var maxWorker, out var maxIo);
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.GetAvailableThreads(out var availableWorker, out var availableIo);

        long pending = ThreadPool.PendingWorkItemCount;
        long completed = ThreadPool.CompletedWorkItemCount;
        int threadCount = ThreadPool.ThreadCount;

        bool? workerTracking = typeof(ThreadPool)
            .GetProperty("EnableWorkerTracking", BindingFlags.NonPublic | BindingFlags.Static)
            ?.GetValue(null) as bool?;

        DateTimeOffset since;
        try
        {
            using var process = Process.GetCurrentProcess();
            since = process.StartTime;
        }
        catch
        {
            since = default;
        }

        return new Dictionary<string, object?>
        {
            ["worker_threads"] = Group(maxWorker, minWorker, availableWorker),
            ["io_threads"] = Group(maxIo, minIo, availableIo),
            ["thread_count"] = threadCount,
            ["pending_work_items"] = pending,
            ["completed_work_items"] = completed,
            ["queue_depth"] = pending,
            ["since"] = since == default ? null : since.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz"),
            ["message"] = null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["worker_tracking_enabled"] = workerTracking,
                ["completed_items_since"] = "process start",
                ["queue_depth_source"] = "ThreadPool.PendingWorkItemCount",
                ["note"] = "The runtime's own thread-pool counters, read in constant time; nothing is queued, no sampler is switched on.",
            },
        };
    }

    private static Dictionary<string, object?> Group(int max, int min, int available) => new()
    {
        ["max"] = max,
        ["min"] = min,
        ["available"] = available,
        ["busy"] = Math.Max(0, max - available),
    };
}
