namespace DebugAgents;

/// <summary>
/// Allocation profiler (M8 step 3 contract `get_alloc_profile`): a window over the runtime's allocation tick events
/// (about one per 100 KB allocated, with the type and the first frame of the calling stack), aggregated per site;
/// the total comes from <c>GC.GetTotalAllocatedBytes</c> over the same window.
/// </summary>
public static class AllocProfileInspector
{
    [DebugTool("get_alloc_profile", "Where the process allocated memory in a window (duration_seconds 1 to 30, default 5): bytes per calling site from the runtime's allocation ticks (about one per 100 KB), total bytes exact from GC.GetTotalAllocatedBytes; one sampler at a time with start_cpu_profile", TimeoutSeconds = 35)]
    public static Task<object> GetAllocProfile(
        [ToolParam("Length of the window in seconds, 1 to 30 (default 5)", Required = false)] int duration_seconds = 5,
        [ToolParam("Sites to return, 1 to 200 (default 20)", Required = false)] int limit = 20)
        => AllocProfileState.RunAsync(duration_seconds, limit, ToolExecutionContext.CurrentToken);
}

/// <summary>
/// State of <c>get_alloc_profile</c>: whether a window is being measured, and the measurement itself.
/// </summary>
internal static class AllocProfileState
{
    private static int _measuring;

    /// <summary>A window is open right now (the process's single sampler is held by this tool).</summary>
    internal static bool IsMeasuring => Volatile.Read(ref _measuring) == 1;

    /// <summary>Replaces the parse step in tests (to exercise a failing parse without leaking a session).</summary>
    internal static Func<byte[], int, bool, AllocTraceResult>? StopAndParseOverrideForTests;

    internal static void ResetForTests()
    {
        StopAndParseOverrideForTests = null;
        ProfilerGate.Release(ProfilerKind.Allocation);
        Volatile.Write(ref _measuring, 0);
    }

    private static string Rfc3339(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    private static Dictionary<string, object?> Unavailable(string message) => new()
    {
        ["available"] = false,
        ["window_seconds"] = null,
        ["since"] = null,
        ["total_bytes"] = null,
        ["sampled"] = true,
        ["sites"] = null,
        ["truncated"] = false,
        ["message"] = message,
        ["error"] = null,
        ["tick_bytes"] = null,
        ["dotnet"] = new Dictionary<string, object?>
        {
            ["tick_bytes"] = null,
            ["tick_count"] = 0,
            ["heap_count"] = 0,
            ["sites_count"] = 0,
            ["self_bytes_excluded"] = 0,
            ["bytes_unattributed"] = 0,
            ["ticks_without_stack"] = 0,
            ["tool_overhead_bytes"] = 0,
            ["total_bytes_source"] = "GC.GetTotalAllocatedBytes",
            ["sampler"] = "eventpipe",
            ["note"] = message,
        },
    };

    internal static async Task<object> RunAsync(int durationSeconds, int limit, CancellationToken cancellationToken)
    {
        // Clamped parameters (an out-of-range value is brought to the bound); the defaults apply when absent.
        var window = Math.Clamp(durationSeconds, 1, 30);
        var clampedLimit = Math.Clamp(limit, 1, 200);

        // The process has one EventPipe sampling session: the CPU profiler and this tool take turns.
        var holder = ProfilerGate.OwnerName;
        if (holder == "start_cpu_profile")
        {
            return Unavailable("CPU sampling (start_cpu_profile) holds this process's single EventPipe session; call stop_cpu_profile, then get_alloc_profile again.");
        }

        if (holder == "get_alloc_profile" || !ProfilerGate.TryAcquire(ProfilerKind.Allocation))
        {
            return Unavailable("Another get_alloc_profile window is running; call it again once that window has ended.");
        }

        Volatile.Write(ref _measuring, 1);
        try
        {
            if (!EventPipeAllocSampler.TryStart(out var session, out var reason))
            {
                return Unavailable($"{reason} Allocation sampling needs the runtime's diagnostics IPC: start the process without DOTNET_EnableDiagnostics=0 (or COMPlus_EnableDiagnostics=0).");
            }

            // The window opens once the session is established, so the session's own start-up cost is not
            // counted as the host's allocation.
            var since = DateTimeOffset.UtcNow;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            AllocTraceResult parsed;
            long allocatedAfter;
            TimeSpan measured;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(window), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // The window closes before the session is stopped: the rundown the runtime emits at stop and the
                // parse of the trace are this tool's own cost, reported as tool_overhead_bytes, not as the host's.
                allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
                measured = DateTimeOffset.UtcNow - since;

                // Whatever happens to the window (it ends, the call is cancelled or times out, the host is
                // stopping), the EventPipe session is stopped and disposed here, before anything else.
                parsed = StopSession(session!, cancellationToken);
            }

            var toolOverhead = GC.GetTotalAllocatedBytes(precise: true) - allocatedAfter;
            return BuildAnswer(parsed, window, clampedLimit, since, allocatedAfter - allocatedBefore, measured, toolOverhead);
        }
        finally
        {
            Volatile.Write(ref _measuring, 0);
            ProfilerGate.Release(ProfilerKind.Allocation);
        }
    }

    private static AllocTraceResult StopSession(EventPipeTraceSession session, CancellationToken cancellationToken)
    {
        // The session is stopped and disposed first, whatever the parse does afterwards.
        var (bytes, length, truncated) = EventPipeAllocSampler.Collect(session, cancellationToken);
        try
        {
            return StopAndParseOverrideForTests != null
                ? StopAndParseOverrideForTests(bytes, length, truncated)
                : EventPipeAllocSampler.Parse(bytes, length, truncated);
        }
        catch (Exception ex)
        {
            return new AllocTraceResult(0, new List<AllocTick>(), null, 0, false, truncated, $"Allocation ticks could not be read: {ex.Message}");
        }
        finally
        {
            EventPipeAllocSampler.ReturnTrace(bytes);
        }
    }

    /// <summary>The answer for a parsed result and a given window total (tests of the reporting rules).</summary>
    internal static object BuildAnswerForTests(AllocTraceResult parsed, long totalBytes, long toolOverheadBytes = 0) =>
        BuildAnswer(parsed, 5, 20, DateTimeOffset.UtcNow, totalBytes, TimeSpan.FromSeconds(5), toolOverheadBytes);

    private static Dictionary<string, object?> BuildAnswer(
        AllocTraceResult parsed, int window, int limit, DateTimeOffset since, long totalBytes, TimeSpan measured, long toolOverheadBytes)
    {
        if (parsed.Error != null)
        {
            return new Dictionary<string, object?>
            {
                ["available"] = true,
                ["window_seconds"] = window,
                ["since"] = Rfc3339(since),
                ["total_bytes"] = totalBytes,
                ["sampled"] = true,
                ["sites"] = null,
                ["truncated"] = false,
                ["message"] = $"The allocation events of the window could not be read: {parsed.Error}",
                ["error"] = parsed.Error,
                ["tick_bytes"] = null,
                ["dotnet"] = new Dictionary<string, object?>
                {
                    ["tick_bytes"] = null,
                    ["tick_count"] = 0,
                    ["heap_count"] = 0,
                    ["sites_count"] = 0,
                    ["self_bytes_excluded"] = 0,
                    ["bytes_unattributed"] = 0,
                    ["ticks_without_stack"] = 0,
                    ["tool_overhead_bytes"] = toolOverheadBytes,
                    ["total_bytes_source"] = "GC.GetTotalAllocatedBytes",
                    ["window_measured_seconds"] = Math.Round(measured.TotalSeconds, 2),
                    ["trace_truncated"] = parsed.Truncated,
                    ["sampler"] = "eventpipe",
                },
            };
        }

        // The sampler's own allocations (reading the trace, the array pool's fresh blocks under its frame) are
        // not the host's: left out of the sites and counted. Judged by any frame of the stack, not the leaf only.
        static bool IsSelf(AllocTick t) => t.FromSampler || (t.LeafFrame?.StartsWith("DebugAgents.", StringComparison.Ordinal) ?? false);
        var selfTicks = parsed.Ticks.Where(IsSelf).ToList();
        var selfBytes = selfTicks.Sum(t => (long)t.Bytes);

        // Sites: bytes per first (leaf) frame of the allocation's calling stack, most first.
        var sites = parsed.Ticks
            .Where(t => t.LeafFrame != null && !IsSelf(t))
            .GroupBy(t => t.LeafFrame!)
            .Select(g => new Dictionary<string, object?>
            {
                ["function"] = g.Key,
                ["file"] = null,
                ["line"] = null,
                ["bytes"] = g.Sum(t => (long)t.Bytes),
                ["count"] = g.Count(),
                ["type_name"] = g.GroupBy(t => t.TypeName).OrderByDescending(x => x.Sum(t => (long)t.Bytes)).First().Key,
            })
            .OrderByDescending(s => (long)s["bytes"]!)
            .ToList();

        var notes = new List<string>();
        object? sitesValue;
        if (parsed.TickCount > 0 && !parsed.HadStacks)
        {
            sitesValue = null;
            notes.Add($"The runtime reported {parsed.TickCount} allocation tick(s) but no calling stacks, so no site can be attributed; total_bytes is exact. This is intermittent: call get_alloc_profile again, or use a shorter window.");
        }
        else
        {
            sitesValue = sites.Take(limit).ToList();
            if (sites.Count == 0)
            {
                notes.Add(parsed.TickCount == 0
                    ? "No allocation tick in the window: the runtime emits one per about 100 KB allocated, so less than that was allocated; total_bytes is exact."
                    : $"All {parsed.TickCount} allocation tick(s) of the window came from the debug agent's own trace reading; the host allocated less than one tick interval (about {parsed.TickBytes} bytes) in the window; total_bytes is exact.");
            }
        }

        // Ticks the runtime sent without a usable stack: their bytes are in total_bytes but belong to no site.
        if (parsed.TicksWithoutStack > 0 && parsed.HadStacks)
        {
            notes.Add($"{parsed.TicksWithoutStack} of {parsed.TickCount} allocation ticks came without a usable calling stack, so about {parsed.BytesUnattributed} bytes are not attributed to any site; total_bytes is exact. This is intermittent: call get_alloc_profile again, or use a shorter window.");
        }

        // The tool's own share, said at the top level when it dominates the figure.
        if (totalBytes > 0 && selfBytes > totalBytes / 2)
        {
            notes.Add($"About {selfBytes} of the {totalBytes} bytes in total_bytes were allocated by this tool's own sampling mechanism (reading the trace), not by the host.");
        }

        if (parsed.Truncated)
        {
            notes.Add("The trace buffer reached its cap; some ticks of the window were not read.");
        }

        var truncated = sites.Count > limit;

        return new Dictionary<string, object?>
        {
            ["available"] = true,
            ["window_seconds"] = window,
            ["since"] = Rfc3339(since),
            ["total_bytes"] = totalBytes,
            ["sampled"] = true,
            ["sites"] = sitesValue,
            ["truncated"] = truncated,
            ["message"] = notes.Count == 0 ? null : string.Join(" ", notes),
            ["error"] = null,
            ["tick_bytes"] = parsed.TickBytes,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["tick_bytes"] = parsed.TickBytes,
                ["tick_count"] = parsed.TickCount,
                ["heap_count"] = parsed.HeapCount,
                ["sites_count"] = sites.Count,
                ["self_bytes_excluded"] = selfBytes,
                ["bytes_attributed"] = sites.Sum(s => (long)s["bytes"]!),
                ["bytes_unattributed"] = parsed.BytesUnattributed,
                ["ticks_without_stack"] = parsed.TicksWithoutStack,
                ["stacks_missing"] = parsed.TicksWithoutStack > 0,
                ["tool_overhead_bytes"] = toolOverheadBytes,
                ["total_bytes_source"] = "GC.GetTotalAllocatedBytes",
                ["window_measured_seconds"] = Math.Round(measured.TotalSeconds, 2),
                ["trace_truncated"] = parsed.Truncated,
                ["sampler"] = "eventpipe",
                ["note"] = parsed.Truncated ? "The trace buffer reached its cap; some ticks of the window were not read." : null,
            },
        };
    }
}
