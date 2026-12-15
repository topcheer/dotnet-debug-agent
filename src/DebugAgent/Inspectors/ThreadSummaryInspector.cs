using System.Diagnostics;

namespace DebugAgents;

/// <summary>
/// The threads of the process under the M8 contract <c>get_thread_summary</c> (the other ports answer it from
/// their runtimes' thread enumerations). The BCL exposes OS threads through <see cref="Process.Threads"/>:
/// id, state and wait reason. It exposes no managed thread enumeration, so a thread's managed name and its
/// background ("daemon") flag are not available: <c>name</c> and <c>daemon</c> are null and <c>dotnet</c> says
/// why. Thread-pool figures are in <c>get_threadpool_stats</c>.
/// </summary>
public static class ThreadSummaryInspector
{
    private const int MaxEntries = 100;

    [DebugTool("get_thread_summary",
        "The OS threads of the process: how many, how many in each state (Running, Wait, Ready...), and id, state, wait reason and start time of up to 100 of them. "
        + "Managed thread names and background flags are not exposed by the runtime (name and daemon are null); thread-pool figures are in get_threadpool_stats.")]
    public static object GetThreadSummary()
    {
        int total;
        int truncated;
        List<object> entries;
        Dictionary<string, int> states;
        Dictionary<string, int> waitReasons;
        string? note = null;
        try
        {
            using var process = Process.GetCurrentProcess();
            var threads = process.Threads.Cast<ProcessThread>().OrderBy(t => t.Id).ToList();
            total = threads.Count;
            truncated = Math.Max(0, total - MaxEntries);
            entries = new List<object>(Math.Min(total, MaxEntries));
            states = new Dictionary<string, int>(StringComparer.Ordinal);
            waitReasons = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in threads)
            {
                var state = SafeState(t);
                states[state] = states.GetValueOrDefault(state) + 1;
                var reason = state == "Wait" ? SafeWaitReason(t) : null;
                if (reason != null) waitReasons[reason] = waitReasons.GetValueOrDefault(reason) + 1;
                if (entries.Count >= MaxEntries) continue;
                entries.Add(new Dictionary<string, object?>
                {
                    ["name"] = null,
                    ["id"] = t.Id,
                    ["state"] = state,
                    ["daemon"] = null,
                    ["wait_reason"] = reason,
                    ["start_time"] = SafeStartTime(t),
                });
            }
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["total_threads"] = null,
                ["threads"] = null,
                ["threads_truncated"] = null,
                ["thread_states"] = null,
                ["daemon_threads"] = null,
                ["peak_threads"] = null,
                ["message"] = $"Process threads could not be read: {ex.Message}",
                ["dotnet"] = new Dictionary<string, object?> { ["thread_source"] = "System.Diagnostics.ProcessThread", ["note"] = ThreadNote },
            };
        }

        if (total == 0) note = "The runtime reports no OS thread for this process.";
        return new Dictionary<string, object?>
        {
            ["total_threads"] = total,
            ["threads"] = entries,
            ["threads_truncated"] = truncated,
            ["thread_states"] = states.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
            ["daemon_threads"] = null,
            ["peak_threads"] = null,
            ["message"] = note,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["thread_source"] = "System.Diagnostics.ProcessThread (OS threads; managed threads are not enumerable through the BCL)",
                ["wait_reasons"] = waitReasons.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                ["max_entries"] = MaxEntries,
                ["note"] = ThreadNote,
            },
        };
    }

    private const string ThreadNote =
        "name and daemon are null: the BCL enumerates OS threads (Process.Threads), which carry no managed thread name or background flag; " +
        "peak_threads is null: the runtime keeps no peak thread count; thread-pool worker and I/O threads are in get_threadpool_stats.";

    private static string SafeState(ProcessThread thread)
    {
        try { return thread.ThreadState.ToString(); }
        catch { return "Unknown"; }
    }

    private static string? SafeWaitReason(ProcessThread thread)
    {
        try { return thread.WaitReason.ToString(); }
        catch { return null; }
    }

    private static string? SafeStartTime(ProcessThread thread)
    {
        // ProcessThread.StartTime is supported on Linux and Windows only (CA1416); null elsewhere, as observed on macOS.
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsWindows())) return null;
        try { return thread.StartTime.ToString("o"); }
        catch { return null; }
    }
}
