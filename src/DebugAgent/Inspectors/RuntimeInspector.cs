using System.Collections;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace DebugAgents;

/// <summary>
/// Built-in .NET runtime inspector tools.
/// </summary>
public static class RuntimeInspector
{
    [DebugTool("get_memory_stats", "Get .NET memory statistics: GC, working set, managed heap")]
    public static object GetMemoryStats()
    {
        var mem = GC.GetTotalMemory(false);
        var proc = Process.GetCurrentProcess();
        return new
        {
            managed_heap_mb = Math.Round(mem / 1024.0 / 1024.0, 2),
            working_set_mb = Math.Round(proc.WorkingSet64 / 1024.0 / 1024.0, 2),
            private_memory_mb = Math.Round(proc.PrivateMemorySize64 / 1024.0 / 1024.0, 2),
            gc_collection_counts = Enumerable.Range(0, GC.MaxGeneration + 1)
                .Select(g => new { generation = g, count = GC.CollectionCount(g) }),
            gc_max_generation = GC.MaxGeneration,
            is_server_gc = GCSettings.IsServerGC,
            gc_latency_mode = GCSettings.LatencyMode.ToString(),
        };
    }

    private static readonly object _gcLock = new();

    /// <summary>
    /// M8 contract `get_gc_stats`: the common keys every port emits plus the .NET detail under `dotnet`.
    /// .NET has no cumulative pause counter, so <c>pause_total_ms</c> and <c>last_gc</c> are null; the pause
    /// share of the last collection is <c>dotnet.pause_time_percentage</c>.
    /// </summary>
    [DebugTool("get_gc_stats", "Garbage collector statistics: collections per generation, live heap size, heap size per generation after the last collection, fragmentation, pinned objects")]
    public static object GetGcStats()
    {
        var info = GC.GetGCMemoryInfo();

        var generationCounts = new Dictionary<string, object?>();
        var dotnet = new Dictionary<string, object?>();
        var collectionCount = 0;
        for (var gen = 0; gen <= GC.MaxGeneration; gen++)
        {
            var count = GC.CollectionCount(gen);
            collectionCount += count;
            generationCounts[$"gen{gen}"] = count;
            dotnet[$"gen{gen}_collections"] = count;
        }

        var generationSizes = new Dictionary<string, object?>();
        var generationInfo = info.GenerationInfo;
        for (var gen = 0; gen <= GC.MaxGeneration && gen < generationInfo.Length; gen++)
            generationSizes[$"gen{gen}_size"] = generationInfo[gen].SizeAfterBytes;

        dotnet["max_generation"] = GC.MaxGeneration;
        dotnet["generation_sizes"] = generationSizes;
        dotnet["fragmented_bytes"] = info.FragmentedBytes;
        dotnet["pinned_object_count"] = info.PinnedObjectsCount;
        dotnet["finalization_pending"] = info.FinalizationPendingCount;
        dotnet["server_gc"] = GCSettings.IsServerGC;
        dotnet["latency_mode"] = GCSettings.LatencyMode.ToString();
        dotnet["pause_time_percentage"] = Math.Round(info.PauseTimePercentage, 2);
        dotnet["total_allocated_bytes"] = GC.GetTotalAllocatedBytes(precise: false);

        return new Dictionary<string, object?>
        {
            ["collection_count"] = collectionCount,
            ["generation_counts"] = generationCounts,
            ["pause_total_ms"] = null,
            ["heap_size_bytes"] = GC.GetTotalMemory(false),
            ["last_gc"] = null,
            ["error"] = null,
            ["dotnet"] = dotnet,
        };
    }
    private static long _lastGcTicks;
    internal static TimeSpan GcCooldown = TimeSpan.FromSeconds(10);

    internal static void ResetGcCooldownForTests()
    {
        lock (_gcLock) _lastGcTicks = 0;
    }

    [DebugTool("trigger_gc", "Trigger garbage collection and show before/after comparison (10s cooldown)", Mutating = true)]
    public static object TriggerGc()
    {
        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        lock (_gcLock)
        {
            if (_lastGcTicks > 0)
            {
                var elapsed = TimeSpan.FromTicks(nowTicks - _lastGcTicks);
                if (elapsed < GcCooldown)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling((GcCooldown - elapsed).TotalSeconds));
                    return new { error = $"trigger_gc is on cooldown; retry in {remaining}s (minimum {(int)GcCooldown.TotalSeconds}s between calls)" };
                }
            }
            _lastGcTicks = nowTicks;
        }

        var before = GC.GetTotalMemory(false);
        var beforeWs = Process.GetCurrentProcess().WorkingSet64;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var after = GC.GetTotalMemory(false);
        var afterWs = Process.GetCurrentProcess().WorkingSet64;
        return new
        {
            managed_before_mb = Math.Round(before / 1024.0 / 1024.0, 2),
            managed_after_mb = Math.Round(after / 1024.0 / 1024.0, 2),
            working_set_before_mb = Math.Round(beforeWs / 1024.0 / 1024.0, 2),
            working_set_after_mb = Math.Round(afterWs / 1024.0 / 1024.0, 2),
            freed_mb = Math.Round((before - after) / 1024.0 / 1024.0, 2),
            total_gc_count = GC.MaxGeneration >= 0 ? GC.CollectionCount(GC.MaxGeneration) : 0,
        };
    }

    [DebugTool("get_thread_pool_info", "Get ThreadPool stats: available threads, queue length")]
    public static object GetThreadPoolInfo()
    {
        ThreadPool.GetAvailableThreads(out int worker, out int completion);
        ThreadPool.GetMinThreads(out int minWorker, out int minCompletion);
        ThreadPool.GetMaxThreads(out int maxWorker, out int maxCompletion);
        return new
        {
            available_worker_threads = worker,
            available_completion_port_threads = completion,
            min_worker_threads = minWorker,
            max_worker_threads = maxWorker,
            min_completion_threads = minCompletion,
            max_completion_threads = maxCompletion,
        };
    }

    [DebugTool("get_runtime_info", "Get .NET runtime info: version, framework, GC mode")]
    public static object GetRuntimeInfo()
    {
        var proc = Process.GetCurrentProcess();
        return new
        {
            dotnet_version = Environment.Version.ToString(),
            framework_description = RuntimeInformation.FrameworkDescription,
            os_description = RuntimeInformation.OSDescription,
            process_architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            gc_server_mode = GCSettings.IsServerGC,
            gc_latency_mode = GCSettings.LatencyMode.ToString(),
            pid = proc.Id,
            machine_name = Environment.MachineName,
            processor_count = Environment.ProcessorCount,
        };
    }

    [DebugTool("get_process_info", "Get process info: PID, uptime, CPU time")]
    public static object GetProcessInfo()
    {
        var proc = Process.GetCurrentProcess();
        return new
        {
            pid = proc.Id,
            ppid = 0, // .NET doesn't expose PPID directly
            start_time = proc.StartTime.ToString("o"),
            uptime_seconds = Math.Round((DateTime.Now - proc.StartTime).TotalSeconds),
            cpu_time = new
            {
                user_seconds = Math.Round(proc.UserProcessorTime.TotalSeconds, 2),
                system_seconds = Math.Round(proc.PrivilegedProcessorTime.TotalSeconds, 2),
                total_seconds = Math.Round(proc.TotalProcessorTime.TotalSeconds, 2),
            },
            threads = proc.Threads.Count,
            modules = proc.Modules.Count,
        };
    }

    [DebugTool("get_environment_variables", "List environment variables (potential secrets masked)")]
    public static object GetEnvironmentVariables(string prefix = "")
    {
        var vars = Environment.GetEnvironmentVariables();
        var result = new Dictionary<string, string>();

        foreach (DictionaryEntry entry in vars)
        {
            var key = entry.Key?.ToString() ?? "";
            var val = entry.Value?.ToString() ?? "";

            if (!string.IsNullOrEmpty(prefix) &&
                !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            result[key] = SecretMasker.MaskIfSecret(key, val);
        }

        return new { variables = result, count = result.Count };
    }

    [DebugTool("get_disk_usage", "Get disk usage for current working directory")]
    public static object GetDiskUsage()
    {
        var drive = new DriveInfo(Directory.GetCurrentDirectory());
        return new
        {
            drive_name = drive.Name,
            total_gb = Math.Round(drive.TotalSize / 1024.0 / 1024.0 / 1024.0, 2),
            free_gb = Math.Round(drive.AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0, 2),
            used_pct = Math.Round((1.0 - (double)drive.AvailableFreeSpace / drive.TotalSize) * 100, 1),
            drive_format = drive.DriveFormat,
            drive_type = drive.DriveType.ToString(),
        };
    }
}
