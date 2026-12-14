using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace DebugAgents;

/// <summary>
/// Represents a single profiled function with timing statistics.
/// </summary>
public record FunctionProfile(
    string MethodName,
    string ClassName,
    double SelfMs,
    double CumulativeMs,
    int SampleCount
);

/// <summary>
/// CPU profiler state — runs a process-wide EventPipe SampleProfiler session in the background
/// alongside System.Runtime event counters and optional manual method timings via RecordMethod.
/// </summary>
public static class CpuProfileState
{
    private static readonly ConcurrentDictionary<string, FunctionProfile> _manualProfiles = new();
    private static readonly ConcurrentDictionary<string, long> _manualSampleCounts = new();
    private static List<FunctionProfile> _sampledProfiles = new();
    private static Dictionary<string, double> _lastRuntimeCounters = new();
    private static CpuMetricsListener? _listener;
    private static EventPipeCpuSampler? _sampler;
    private static Timer? _autoStopTimer;
    private static Task? _pendingStopTask;
    private static volatile bool _isProfiling;
    private static bool _hasCompletedRun;
    private static int _activeDurationSeconds;
    private static DateTimeOffset _profileStart;
    private static DateTimeOffset _profileEnd;
    private static int _lastTotalSamples;
    private static int _lastManagedSamples;
    private static int _lastExternalSamples;
    private static int _lastSampledThreads;
    private static string? _lastSamplerNote;
    private static string? _lastParseError;
    private static string _lastBackend = "eventpipe";
    private static long _generation;
    private static readonly object _lock = new();

    internal static bool IsProfiling => _isProfiling;
    internal static bool HasCompletedRun => _hasCompletedRun;
    internal static int ActiveDurationSeconds => _activeDurationSeconds;
    internal static DateTimeOffset ProfileStart => _profileStart;
    internal static DateTimeOffset ProfileEnd => _profileEnd;
    internal static int LastTotalSamples => _lastTotalSamples;
    internal static int LastManagedSamples => _lastManagedSamples;
    internal static int LastExternalSamples => _lastExternalSamples;
    internal static int LastSampledThreads => _lastSampledThreads;
    internal static string? LastSamplerNote => _lastSamplerNote;
    internal static string? LastParseError => _lastParseError;
    internal static string LastBackend => _lastBackend;

    /// <summary>
    /// Record a method execution for profiling. Call from interceptors or manually.
    /// </summary>
    public static void RecordMethod(string className, string methodName, double elapsedMs)
    {
        var key = $"{className}.{methodName}";
        _manualSampleCounts.AddOrUpdate(key, 1, (_, c) => c + 1);
        _manualProfiles.AddOrUpdate(key,
            _ => new FunctionProfile(methodName, className, elapsedMs, elapsedMs, 1),
            (_, existing) => new FunctionProfile(
                existing.MethodName,
                existing.ClassName,
                existing.SelfMs + elapsedMs,
                existing.CumulativeMs + elapsedMs,
                existing.SampleCount + 1
            ));
    }

    internal static (bool Started, string Status, int DurationInEffect, DateTimeOffset StartedAt, string Backend, string? SamplerNote) StartProfiling(int durationSeconds)
    {
        lock (_lock)
        {
            if (_isProfiling)
                return (false, "already_running", _activeDurationSeconds, _profileStart, _lastBackend, _lastSamplerNote);

            // The process has one EventPipe sampling session: get_alloc_profile and this tool take turns.
            if (ProfilerGate.Current != ProfilerKind.None || !ProfilerGate.TryAcquire(ProfilerKind.Cpu))
            {
                return (false, "blocked", durationSeconds, default, _lastBackend, _lastSamplerNote);
            }

            _manualProfiles.Clear();
            _manualSampleCounts.Clear();
            _sampledProfiles = new List<FunctionProfile>();
            _lastRuntimeCounters = new Dictionary<string, double>();
            _lastTotalSamples = 0;
            _lastManagedSamples = 0;
            _lastExternalSamples = 0;
            _lastSampledThreads = 0;
            _lastSamplerNote = null;
            _lastParseError = null;

            _isProfiling = true;
            _activeDurationSeconds = durationSeconds;
            _profileStart = DateTimeOffset.UtcNow;
            var myGen = ++_generation;

            try
            {
                _listener?.Dispose();
                _listener = new CpuMetricsListener();
            }
            catch
            {
                // EventListener creation may fail in restricted environments.
            }

            if (EventPipeCpuSampler.TryStart(out var sampler, out var reason))
            {
                _sampler = sampler;
                _lastBackend = "eventpipe";
                _lastSamplerNote = null;
            }
            else
            {
                _sampler = null;
                _lastBackend = "manual_only";
                _lastSamplerNote = reason;
            }

            _autoStopTimer?.Dispose();
            _autoStopTimer = new Timer(_ => StopProfilingIfGeneration(myGen), null, durationSeconds * 1000, Timeout.Infinite);
            return (true, "started", durationSeconds, _profileStart, _lastBackend, _lastSamplerNote);
        }
    }

    private static void StopProfilingIfGeneration(long expectedGeneration)
    {
        EventPipeCpuSampler? samplerToStop = null;
        CpuMetricsListener? listenerToDispose = null;
        DateTimeOffset start;
        DateTimeOffset end;
        TaskCompletionSource? completion = null;

        lock (_lock)
        {
            if (!_isProfiling || _generation != expectedGeneration)
                return;

            _isProfiling = false;
            _profileEnd = DateTimeOffset.UtcNow;
            start = _profileStart;
            end = _profileEnd;
            _autoStopTimer?.Dispose();
            _autoStopTimer = null;
            ProfilerGate.Release(ProfilerKind.Cpu);

            samplerToStop = _sampler;
            _sampler = null;
            listenerToDispose = _listener;
            _listener = null;
            if (listenerToDispose != null)
                _lastRuntimeCounters = listenerToDispose.GetCounters();
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingStopTask = completion.Task;
        }

        try
        {
            FinishStopOutsideLock(expectedGeneration, start, end, samplerToStop, listenerToDispose);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    internal static bool StopProfiling()
    {
        EventPipeCpuSampler? samplerToStop = null;
        CpuMetricsListener? listenerToDispose = null;
        Task? waitTask = null;
        long gen;
        DateTimeOffset start;
        DateTimeOffset end;
        TaskCompletionSource? completion = null;

        lock (_lock)
        {
            if (!_isProfiling)
            {
                waitTask = _pendingStopTask;
            }
            else
            {
                _isProfiling = false;
                _profileEnd = DateTimeOffset.UtcNow;
                gen = _generation;
                start = _profileStart;
                end = _profileEnd;
                _autoStopTimer?.Dispose();
                _autoStopTimer = null;
                ProfilerGate.Release(ProfilerKind.Cpu);

                samplerToStop = _sampler;
                _sampler = null;
                listenerToDispose = _listener;
                _listener = null;
                if (listenerToDispose != null)
                    _lastRuntimeCounters = listenerToDispose.GetCounters();
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingStopTask = completion.Task;

                goto DoStop;
            }
        }

        // If auto-stop already flipped _isProfiling=false and is still draining rundown symbols,
        // wait briefly so stop_cpu_profile sees the completed run instead of "not_running".
        if (waitTask != null)
        {
            try { waitTask.Wait(TimeSpan.FromSeconds(6)); } catch { }
        }
        return false;

    DoStop:
        try
        {
            FinishStopOutsideLock(gen, start, end, samplerToStop, listenerToDispose);
        }
        finally
        {
            completion.TrySetResult();
        }
        return true;
    }

    private static void FinishStopOutsideLock(
        long expectedGeneration,
        DateTimeOffset start,
        DateTimeOffset end,
        EventPipeCpuSampler? samplerToStop,
        CpuMetricsListener? listenerToDispose)
    {
        try { listenerToDispose?.Dispose(); } catch { }

        NetTraceSampleResult? parsed = null;
        if (samplerToStop != null)
        {
            try
            {
                parsed = samplerToStop.StopAndParse(end - start, ToolExecutionContext.CurrentToken);
            }
            catch (Exception ex)
            {
                parsed = new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(), ex.Message, Error: ex.Message);
            }
        }

        lock (_lock)
        {
            // Only publish into the last-run snapshot if another start has not superseded us.
            if (_generation != expectedGeneration)
                return;

            _hasCompletedRun = true;
            if (parsed != null)
            {
                _sampledProfiles = parsed.Error == null ? parsed.Functions : new List<FunctionProfile>();
                _lastTotalSamples = parsed.Error == null ? parsed.TotalSamples : 0;
                _lastManagedSamples = parsed.Error == null ? parsed.ManagedSamples : 0;
                _lastExternalSamples = parsed.Error == null ? parsed.ExternalSamples : 0;
                _lastSampledThreads = parsed.Error == null ? parsed.SampledThreads : 0;
                _lastParseError = parsed.Error;
                if (!string.IsNullOrEmpty(parsed.DiagnosticNote))
                    _lastSamplerNote = parsed.DiagnosticNote;
            }
            else
            {
                _lastParseError = null;
                _lastTotalSamples = _manualProfiles.Values.Sum(p => p.SampleCount);
            }
        }
    }

    internal static Dictionary<string, double> GetRuntimeCounters()
    {
        lock (_lock)
        {
            if (_listener != null)
                return _listener.GetCounters();
            return new Dictionary<string, double>(_lastRuntimeCounters);
        }
    }

    internal static List<FunctionProfile> GetProfiles()
    {
        List<FunctionProfile> sampled;
        lock (_lock)
        {
            sampled = new List<FunctionProfile>(_sampledProfiles);
        }

        var merged = new Dictionary<string, FunctionProfile>(StringComparer.Ordinal);
        foreach (var p in sampled)
        {
            var key = FormatFunctionName(p);
            merged[key] = p;
        }
        foreach (var p in _manualProfiles.Values)
        {
            var key = FormatFunctionName(p);
            if (merged.TryGetValue(key, out var existing))
            {
                merged[key] = new FunctionProfile(
                    existing.MethodName,
                    existing.ClassName,
                    Math.Round(existing.SelfMs + p.SelfMs, 2),
                    Math.Round(existing.CumulativeMs + p.CumulativeMs, 2),
                    existing.SampleCount + p.SampleCount);
            }
            else
            {
                merged[key] = p;
            }
        }
        return merged.Values.ToList();
    }

    internal static int GetTotalSamples()
    {
        lock (_lock)
        {
            var manualSamples = _manualProfiles.Values.Sum(p => p.SampleCount);
            return _lastTotalSamples + (_lastBackend == "eventpipe" ? manualSamples : 0);
        }
    }

    internal static string FormatFunctionName(FunctionProfile p) =>
        string.IsNullOrEmpty(p.ClassName) ? p.MethodName : $"{p.ClassName}.{p.MethodName}";

    internal static void ClearProfiles()
    {
        lock (_lock)
        {
            _manualProfiles.Clear();
            _manualSampleCounts.Clear();
            _sampledProfiles = new List<FunctionProfile>();
        }
    }

    internal static void ResetForTests()
    {
        StopProfiling();
        ProfilerGate.Release(ProfilerKind.Cpu);
        lock (_lock)
        {
            _pendingStopTask = null;
            _manualProfiles.Clear();
            _manualSampleCounts.Clear();
            _sampledProfiles = new List<FunctionProfile>();
            _lastRuntimeCounters = new Dictionary<string, double>();
            _hasCompletedRun = false;
            _activeDurationSeconds = 0;
            _profileStart = default;
            _profileEnd = default;
            _lastTotalSamples = 0;
            _lastManagedSamples = 0;
            _lastExternalSamples = 0;
            _lastSampledThreads = 0;
            _lastSamplerNote = null;
            _lastParseError = null;
            _lastBackend = "eventpipe";
        }
    }

    internal static void InjectCompletedParseResultForTests(NetTraceSampleResult parsed, TimeSpan elapsed)
    {
        lock (_lock)
        {
            _isProfiling = false;
            _hasCompletedRun = true;
            _profileEnd = DateTimeOffset.UtcNow;
            _profileStart = _profileEnd - elapsed;
            _sampledProfiles = parsed.Error == null ? parsed.Functions : new List<FunctionProfile>();
            _lastTotalSamples = parsed.Error == null ? parsed.TotalSamples : 0;
            _lastManagedSamples = parsed.Error == null ? parsed.ManagedSamples : 0;
            _lastExternalSamples = parsed.Error == null ? parsed.ExternalSamples : 0;
            _lastSampledThreads = parsed.Error == null ? parsed.SampledThreads : 0;
            _lastParseError = parsed.Error;
            _lastSamplerNote = parsed.DiagnosticNote;
            _lastBackend = "eventpipe";
        }
    }
}

/// <summary>
/// EventListener that captures System.Runtime CPU/memory counters during profiling.
/// </summary>
internal class CpuMetricsListener : EventListener
{
    private readonly ConcurrentDictionary<string, double> _counters = new();

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        try
        {
            if (eventSource.Name == "System.Runtime"
                || eventSource.Name.Contains("AspNetCore")
                || eventSource.Name.StartsWith("Microsoft-"))
            {
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All,
                    new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
            }
        }
        catch { }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        try
        {
            if (eventData.EventName == "EventCounters" && eventData.Payload != null)
            {
                foreach (var item in eventData.Payload)
                {
                    if (item is IDictionary<string, object> dict)
                    {
                        var name = dict.TryGetValue("DisplayName", out var dn) ? dn?.ToString() : null;
                        if (name == null) continue;

                        double value = 0;
                        if (dict.TryGetValue("Mean", out var meanVal) && meanVal is IConvertible m)
                            value = Convert.ToDouble(m);
                        else if (dict.TryGetValue("Increment", out var incVal) && incVal is IConvertible inc)
                            value = Convert.ToDouble(inc);

                        if (value != 0)
                            _counters[name] = value;
                    }
                }
            }
        }
        catch { }
    }

    public Dictionary<string, double> GetCounters()
    {
        var snapshot = new Dictionary<string, double>();
        foreach (var kvp in _counters)
            snapshot[kvp.Key] = kvp.Value;
        return snapshot;
    }
}

/// <summary>
/// CPU profiling inspector — process-wide EventPipe sampling across all managed threads,
/// System.Runtime event counters, and optional manual method timing.
/// </summary>
public static class CpuProfileInspector
{
    [DebugTool("start_cpu_profile", "Start sampling CPU across all managed threads and return at once; auto-stops after duration_seconds (1-120, default 10) or on stop_cpu_profile")]
    public static object StartCpuProfile(
        [ToolParam("Seconds before auto-stopping, 1 to 120 (default 10)", Required = false)] int duration_seconds = 10)
    {
        var duration = Math.Clamp(duration_seconds, 1, 120);
        try
        {
            var (started, status, inEffect, startedAt, backend, note) = CpuProfileState.StartProfiling(duration);
            if (!started && status == "blocked")
            {
                // The process has one EventPipe sampling session and get_alloc_profile holds it right now.
                return new Dictionary<string, object?>
                {
                    ["status"] = "error",
                    ["active"] = false,
                    ["duration_seconds"] = duration,
                    ["started_at"] = null,
                    ["message"] = null,
                    ["error"] = "get_alloc_profile is measuring an allocation window; the process has one sampling session. Call start_cpu_profile again once that window has ended.",
                    ["hint"] = null,
                };
            }

            if (!started)
            {
                return new Dictionary<string, object?>
                {
                    ["status"] = "already_running",
                    ["active"] = true,
                    ["duration_seconds"] = inEffect,
                    ["started_at"] = startedAt.ToString("O"),
                    ["message"] = $"CPU profiling is already active ({inEffect}s window). Call stop_cpu_profile to stop it and read the results.",
                    ["error"] = null,
                    ["hint"] = "Use CpuProfileState.RecordMethod(class, method, elapsedMs) to add manual timings alongside EventPipe samples.",
                    ["dotnet"] = new Dictionary<string, object?>
                    {
                        ["backend"] = backend,
                        ["sampler_note"] = note,
                    },
                };
            }

            var message = backend == "eventpipe"
                ? $"CPU profiling started across all managed threads via EventPipe SampleProfiler; auto-stops after {inEffect}s or on stop_cpu_profile."
                : $"CPU profiling started without EventPipe ({note}); only manual CpuProfileState.RecordMethod calls and runtime counters will be recorded for {inEffect}s.";

            return new Dictionary<string, object?>
            {
                ["status"] = "started",
                ["active"] = true,
                ["duration_seconds"] = inEffect,
                ["started_at"] = startedAt.ToString("O"),
                ["message"] = message,
                ["error"] = null,
                ["hint"] = "Use CpuProfileState.RecordMethod(class, method, elapsedMs) from your code for manual timings in addition to automatic EventPipe sampling.",
                ["dotnet"] = new Dictionary<string, object?>
                {
                    ["backend"] = backend,
                    ["sampler_note"] = note,
                },
            };
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["status"] = "error",
                ["active"] = CpuProfileState.IsProfiling,
                ["duration_seconds"] = duration,
                ["started_at"] = CpuProfileState.IsProfiling ? CpuProfileState.ProfileStart.ToString("O") : null,
                ["message"] = null,
                ["error"] = ex.Message,
                ["hint"] = null,
            };
        }
    }

    [DebugTool("stop_cpu_profile", "Stop the running CPU profile (or read the last finished one) and return the top functions")]
    public static object StopCpuProfile()
    {
        try
        {
            string status;
            if (CpuProfileState.StopProfiling())
            {
                status = "stopped";
            }
            else if (CpuProfileState.HasCompletedRun)
            {
                status = "completed";
            }
            else
            {
                return new Dictionary<string, object?>
                {
                    ["status"] = "not_running",
                    ["elapsed_seconds"] = null,
                    ["total_samples"] = null,
                    ["top_functions"] = null,
                    ["message"] = "No CPU profile is running and none has finished yet. Call start_cpu_profile first.",
                    ["profile_duration_seconds"] = null,
                    ["total_methods_profiled"] = 0,
                    ["top_methods"] = null,
                    ["runtime_counters"] = null,
                    ["counter_note"] = null,
                };
            }

            var profiles = CpuProfileState.GetProfiles();
            var elapsed = CpuProfileState.ProfileEnd - CpuProfileState.ProfileStart;
            var elapsedSeconds = Math.Round(Math.Max(0, elapsed.TotalSeconds), 3);
            var counters = CpuProfileState.GetRuntimeCounters();
            var parseError = CpuProfileState.LastParseError;

            if (!string.IsNullOrEmpty(parseError))
            {
                return new Dictionary<string, object?>
                {
                    ["status"] = status,
                    ["elapsed_seconds"] = elapsedSeconds,
                    ["total_samples"] = null,
                    ["top_functions"] = null,
                    ["error"] = parseError,
                    ["message"] = $"EventPipe profile capture could not be parsed: {parseError}",
                    ["profile_duration_seconds"] = Math.Round(elapsedSeconds, 2),
                    ["total_methods_profiled"] = 0,
                    ["top_methods"] = null,
                    ["runtime_counters"] = counters.Count > 0 ? counters : null,
                    ["counter_note"] = counters.Count == 0
                        ? "System.Runtime event counters need ~1s of runtime before the first tick arrives."
                        : null,
                    ["dotnet"] = new Dictionary<string, object?>
                    {
                        ["backend"] = CpuProfileState.LastBackend,
                        ["managed_samples"] = 0,
                        ["external_samples"] = 0,
                        ["sampled_threads"] = 0,
                        ["sampler_note"] = CpuProfileState.LastSamplerNote,
                    },
                };
            }

            var totalSamples = CpuProfileState.GetTotalSamples();

            var topEntries = profiles
                .OrderByDescending(p => p.CumulativeMs)
                .ThenByDescending(p => p.SelfMs)
                .Take(20)
                .ToList();

            var topFunctions = topEntries.Select(ToContractFunction).ToList();
            var topMethods = topEntries.Select(ToLegacyMethod).ToList();

            return new Dictionary<string, object?>
            {
                ["status"] = status,
                ["elapsed_seconds"] = elapsedSeconds,
                ["total_samples"] = totalSamples,
                ["top_functions"] = topFunctions,
                ["profile_duration_seconds"] = Math.Round(elapsedSeconds, 2),
                ["total_methods_profiled"] = profiles.Count,
                ["top_methods"] = topMethods,
                ["runtime_counters"] = counters.Count > 0 ? counters : null,
                ["counter_note"] = counters.Count == 0
                    ? "System.Runtime event counters need ~1s of runtime before the first tick arrives."
                    : null,
                ["dotnet"] = new Dictionary<string, object?>
                {
                    ["backend"] = CpuProfileState.LastBackend,
                    ["managed_samples"] = CpuProfileState.LastManagedSamples,
                    ["external_samples"] = CpuProfileState.LastExternalSamples,
                    ["sampled_threads"] = CpuProfileState.LastSampledThreads,
                    ["sampler_note"] = CpuProfileState.LastSamplerNote,
                },
            };
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["status"] = "not_running",
                ["elapsed_seconds"] = null,
                ["total_samples"] = null,
                ["top_functions"] = null,
                ["error"] = ex.Message,
                ["profile_duration_seconds"] = null,
                ["total_methods_profiled"] = 0,
                ["top_methods"] = null,
                ["runtime_counters"] = null,
                ["counter_note"] = null,
            };
        }
    }

    [DebugTool("get_top_functions", "Top functions of the last CPU profile, sorted by total, self, samples or calls (limit 1-200)")]
    public static object GetTopFunctions(
        [ToolParam("Functions to return, 1 to 200 (default 20)", Required = false)] int limit = 20,
        [ToolParam("Sort by: total (default), self, samples, or calls (cumulative and count also accepted)", Required = false)] string sort_by = "total")
    {
        var clampedLimit = limit > 0 ? Math.Clamp(limit, 1, 200) : 20;
        var appliedSort = NormalizeSort(sort_by);

        try
        {
            var profiles = CpuProfileState.GetProfiles();
            if (profiles.Count == 0)
            {
                return new Dictionary<string, object?>
                {
                    ["count"] = 0,
                    ["sort_by"] = appliedSort,
                    ["functions"] = null,
                    ["message"] = "No profiling data available. Run start_cpu_profile then stop_cpu_profile first.",
                    ["total_methods"] = 0,
                    ["returned"] = 0,
                    ["currently_profiling"] = CpuProfileState.IsProfiling,
                };
            }

            IEnumerable<FunctionProfile> sorted = appliedSort switch
            {
                "self" => profiles.OrderByDescending(p => p.SelfMs).ThenByDescending(p => p.CumulativeMs),
                "samples" or "calls" => profiles.OrderByDescending(p => p.SampleCount).ThenByDescending(p => p.CumulativeMs),
                _ => profiles.OrderByDescending(p => p.CumulativeMs).ThenByDescending(p => p.SelfMs),
            };

            var topFunctions = sorted
                .Take(clampedLimit)
                .Select(ToContractFunction)
                .ToList();

            return new Dictionary<string, object?>
            {
                ["count"] = topFunctions.Count,
                ["sort_by"] = appliedSort,
                ["functions"] = topFunctions,
                ["message"] = null,
                ["total_methods"] = profiles.Count,
                ["returned"] = topFunctions.Count,
                ["currently_profiling"] = CpuProfileState.IsProfiling,
            };
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object?>
            {
                ["count"] = 0,
                ["sort_by"] = appliedSort,
                ["functions"] = null,
                ["error"] = ex.Message,
                ["total_methods"] = 0,
                ["returned"] = 0,
                ["currently_profiling"] = CpuProfileState.IsProfiling,
            };
        }
    }

    private static string NormalizeSort(string? sortBy) =>
        (sortBy ?? "").Trim().ToLowerInvariant() switch
        {
            "self" => "self",
            "samples" or "count" => "samples",
            "calls" => "calls",
            _ => "total",
        };

    private static Dictionary<string, object?> ToContractFunction(FunctionProfile p) => new()
    {
        ["function"] = CpuProfileState.FormatFunctionName(p),
        ["file"] = null,
        ["line"] = null,
        ["self_ms"] = Math.Round(p.SelfMs, 2),
        ["total_ms"] = Math.Round(p.CumulativeMs, 2),
        ["samples"] = p.SampleCount,
        ["calls"] = null,
        // Existing .NET keys stay alongside the contract keys (K4).
        ["method_name"] = p.MethodName,
        ["class_name"] = p.ClassName,
        ["cumulative_ms"] = Math.Round(p.CumulativeMs, 2),
        ["sample_count"] = p.SampleCount,
        ["avg_ms"] = p.SampleCount > 0 ? Math.Round(p.CumulativeMs / p.SampleCount, 2) : 0,
    };

    private static Dictionary<string, object?> ToLegacyMethod(FunctionProfile p) => new()
    {
        ["method_name"] = p.MethodName,
        ["class_name"] = p.ClassName,
        ["self_ms"] = Math.Round(p.SelfMs, 2),
        ["cumulative_ms"] = Math.Round(p.CumulativeMs, 2),
        ["sample_count"] = p.SampleCount,
        ["avg_ms"] = p.SampleCount > 0 ? Math.Round(p.CumulativeMs / p.SampleCount, 2) : 0,
    };
}
