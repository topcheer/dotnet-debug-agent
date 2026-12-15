using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;

namespace DebugAgents;

/// <summary>
/// One System.Diagnostics.Metrics instrument as seen through a short-lived <see cref="MeterListener"/>.
/// </summary>
internal sealed record InstrumentReading(
    string Name,
    string Description,
    string Unit,
    string Type,
    string MeterName,
    object? LastValue,
    int MeasurementCount);

/// <summary>
/// One EventCounter as reported by an event source (DisplayName, Mean or Increment, DisplayUnits).
/// </summary>
internal sealed record EventCounterReading(string Name, object? Value, string Units, string Source);

/// <summary>
/// Metrics inspector — .NET runtime metrics, custom meters, event counters, and the value of one metric by name.
/// </summary>
public static class MetricsInspector
{
    [DebugTool("get_system_metrics", "Get .NET runtime metrics: GC collections, heap sizes, exception count, time in GC, allocation rate")]
    public static object GetSystemMetrics()
    {
        var gcInfo = GC.GetGCMemoryInfo();
        var proc = Process.GetCurrentProcess();

        // Use System.Runtime.EventCounters for detailed runtime metrics
        var runtimeMetrics = new Dictionary<string, object?>();

        try
        {
            // GC stats from GCMemoryInfo
            runtimeMetrics["gc_stats"] = new
            {
                gen0_collections = GC.CollectionCount(0),
                gen1_collections = GC.CollectionCount(1),
                gen2_collections = GC.CollectionCount(2),
                total_allocated_mb = Math.Round((double)gcInfo.TotalAvailableMemoryBytes / 1024 / 1024, 2),
                heap_size_bytes = gcInfo.HeapSizeBytes,
                heap_size_mb = Math.Round(gcInfo.HeapSizeBytes / 1024.0 / 1024.0, 2),
                fragmented_bytes = gcInfo.FragmentedBytes,
                pinned_object_count = gcInfo.PinnedObjectsCount,
                finalization_pending = gcInfo.FinalizationPendingCount,
            };

            // Generation-specific heap sizes via GenerationInfo
            var genSizes = new Dictionary<string, long>();
            var genInfo = gcInfo.GenerationInfo;
            for (int gen = 0; gen <= 2 && gen < genInfo.Length; gen++)
                genSizes[$"gen{gen}_size"] = genInfo[gen].SizeAfterBytes;
            runtimeMetrics["generation_sizes"] = genSizes;

            // Process metrics
            runtimeMetrics["process"] = new
            {
                working_set_mb = Math.Round(proc.WorkingSet64 / 1024.0 / 1024.0, 2),
                private_memory_mb = Math.Round(proc.PrivateMemorySize64 / 1024.0 / 1024.0, 2),
                gc_heap_mb = Math.Round(GC.GetTotalMemory(false) / 1024.0 / 1024.0, 2),
                thread_count = proc.Threads.Count,
                handle_count = proc.HandleCount,
            };

            // Exception count from the runtime
            // Note: We use the 'exception-count' event counter from System.Runtime, but it requires an EventListener.
            // For now, we report what's available directly.
            runtimeMetrics["note"] = "For exception count and time-in-GC, use get_event_counters to read System.Runtime EventCounters.";
        }
        catch (Exception ex)
        {
            runtimeMetrics["error"] = ex.Message;
        }

        return runtimeMetrics;
    }

    [DebugTool("get_custom_counters", "List registered System.Diagnostics.Metrics instruments and their current values")]
    public static async Task<object> GetCustomCounters()
    {
        try
        {
            // System.Diagnostics.Metrics exposes no API to enumerate published instruments: a short-lived
            // listener is told about every instrument published while it runs and records what they measure.
            var result = await CaptureInstruments(TimeSpan.FromMilliseconds(200), ToolExecutionContext.CurrentToken).ConfigureAwait(false);

            return new
            {
                total_instruments = result.Count,
                instruments = result.Select(i => new
                {
                    name = i.Name,
                    description = i.Description,
                    unit = i.Unit,
                    type = i.Type,
                    meter_name = i.MeterName,
                    last_value = i.MeasurementCount > 0 ? i.LastValue : null,
                    measurement_count = i.MeasurementCount,
                }).ToList(),
                note = result.Count == 0 ? "No custom meters detected. Use System.Diagnostics.Metrics to create instruments." : null,
            };
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to enumerate meters: {ex.Message}" };
        }
    }

    [DebugTool("get_event_counters", "List registered EventCounters and their values")]
    public static async Task<object> GetEventCounters()
    {
        try
        {
            var readings = await CaptureEventCounters(TimeSpan.FromMilliseconds(500), ToolExecutionContext.CurrentToken).ConfigureAwait(false);

            return new
            {
                total = readings.Count,
                counters = readings.Select(c => new { name = c.Name, value = c.Value, units = c.Units, source = c.Source }).ToList<object>(),
                note = readings.Count == 0 ? "No EventCounters detected. The System.Runtime event source provides counters like cpu-usage, working-set, gc-heap-size, etc." : null,
            };
        }
        catch (Exception ex)
        {
            return new { error = $"Failed to read event counters: {ex.Message}" };
        }
    }

    // ── get_metric_value ──────────────────────────────────────────────────────────────
    //
    // The other ports answer "what is metric X right now" for any registered metric. .NET has three
    // places a metric can live: the agent's flight recorder (get_metric_history only serves these),
    // System.Diagnostics.Metrics instruments and EventCounters. All three are searched, by name.

    [DebugTool("get_metric_value",
        "Current value of one metric by name, searched in three places: the agent's sampled flight recorder (rss_bytes, heap_used_bytes, cpu_percent, thread_count, "
        + "active_requests, request_rate, request_latency_ms, response_5xx_rate, response_4xx_rate, error_rate, gc_pause_ms, gc_count, threadpool_queue_length, handle_count, ...), "
        + "System.Diagnostics.Metrics instruments and EventCounters. Returns matches with source, type, unit and value; when nothing matches, available_metrics lists every name seen.")]
    public static async Task<object> GetMetricValue([ToolParam("Name of the metric (exact; case-insensitive)")] string metric_name)
    {
        if (string.IsNullOrWhiteSpace(metric_name))
            return new { metric_name, found = false, matches = new List<object>(), message = "metric_name is required.", error = (string?)null };

        var matches = new List<Dictionary<string, object?>>();
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. The flight recorder: the newest sample's value (a per-interval metric: its last complete interval).
        foreach (var def in MetricHistory.Definitions()) names.Add(def.Name);
        var sampled = MetricHistory.CurrentValue(metric_name);
        if (sampled != null)
        {
            matches.Add(new Dictionary<string, object?>
            {
                ["name"] = metric_name,
                ["source"] = "flight_recorder",
                ["type"] = sampled.Value.Kind,
                ["unit"] = sampled.Value.Unit,
                ["value"] = sampled.Value.Value,
                ["sampled_at"] = sampled.Value.SampledAt?.ToString("o"),
                ["description"] = sampled.Value.Description,
            });
        }

        // 2. System.Diagnostics.Metrics instruments measured during a short window.
        List<InstrumentReading> instruments;
        try
        {
            instruments = await CaptureInstruments(TimeSpan.FromMilliseconds(200), ToolExecutionContext.CurrentToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            instruments = new List<InstrumentReading>();
            matches.Add(new Dictionary<string, object?> { ["name"] = metric_name, ["source"] = "meter", ["error"] = ex.Message });
        }
        foreach (var i in instruments)
        {
            names.Add(i.Name);
            if (!string.Equals(i.Name, metric_name, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add(new Dictionary<string, object?>
            {
                ["name"] = i.Name,
                ["source"] = "meter",
                ["type"] = i.Type,
                ["unit"] = i.Unit,
                ["value"] = i.MeasurementCount > 0 ? i.LastValue : null,
                ["meter_name"] = i.MeterName,
                ["measurement_count"] = i.MeasurementCount,
                ["description"] = i.Description,
            });
        }

        // 3. EventCounters reported during a short window.
        List<EventCounterReading> counters;
        try
        {
            counters = await CaptureEventCounters(TimeSpan.FromMilliseconds(500), ToolExecutionContext.CurrentToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            counters = new List<EventCounterReading>();
            matches.Add(new Dictionary<string, object?> { ["name"] = metric_name, ["source"] = "event_counter", ["error"] = ex.Message });
        }
        foreach (var c in counters)
        {
            names.Add(c.Name);
            if (!string.Equals(c.Name, metric_name, StringComparison.OrdinalIgnoreCase)) continue;
            matches.Add(new Dictionary<string, object?>
            {
                ["name"] = c.Name,
                ["source"] = "event_counter",
                ["type"] = "event_counter",
                ["unit"] = c.Units,
                ["value"] = c.Value,
                ["event_source"] = c.Source,
            });
        }

        var found = matches.Count > 0;
        string? message = null;
        if (!found)
        {
            message = sampled == null && MetricHistory.Definitions().Any(d => string.Equals(d.Name, metric_name, StringComparison.OrdinalIgnoreCase))
                ? $"The flight recorder samples '{metric_name}' but has no sample yet (the first sample is taken when the agent is mounted, then every DEBUG_AGENT_METRICS_INTERVAL_SECONDS)."
                : $"No metric named '{metric_name}' in the flight recorder, System.Diagnostics.Metrics instruments or EventCounters.";
        }

        return new Dictionary<string, object?>
        {
            ["metric_name"] = metric_name,
            ["found"] = found,
            ["matches"] = matches,
            ["available_metrics"] = found ? null : names.ToList(),
            ["message"] = message,
            ["error"] = (string?)null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["sources_searched"] = new[] { "flight_recorder", "meter", "event_counter" },
                ["flight_recorder_sample_count"] = MetricHistory.SampleCount,
                ["instrument_count"] = instruments.Count,
                ["event_counter_count"] = counters.Count,
                ["match_count"] = matches.Count,
            },
        };
    }

    // Listens to every instrument published during the window and keeps the last measurement of each.
    private static async Task<List<InstrumentReading>> CaptureInstruments(TimeSpan wait, CancellationToken ct)
    {
        var instruments = new ConcurrentDictionary<string, InstrumentReading>(StringComparer.OrdinalIgnoreCase);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            try
            {
                instruments[instrument.Name] = new InstrumentReading(
                    instrument.Name, instrument.Description ?? "", instrument.Unit ?? "", instrument.GetType().Name,
                    instrument.Meter?.Name ?? "Unknown", null, 0);
                l.EnableMeasurementEvents(instrument);
            }
            catch
            {
                // An instrument that cannot be described is skipped; it would not be readable anyway.
            }
        };

        void Record<T>(Instrument instrument, T value)
        {
            var current = instruments.GetOrAdd(instrument.Name, _ => new InstrumentReading(
                instrument.Name, instrument.Description ?? "", instrument.Unit ?? "", instrument.GetType().Name,
                instrument.Meter?.Name ?? "Unknown", null, 0));
            instruments[instrument.Name] = current with { LastValue = value, MeasurementCount = current.MeasurementCount + 1 };
        }

        listener.SetMeasurementEventCallback<double>((inst, value, _, _) => Record(inst, value));
        listener.SetMeasurementEventCallback<long>((inst, value, _, _) => Record(inst, value));
        listener.SetMeasurementEventCallback<int>((inst, value, _, _) => Record(inst, value));
        listener.Start();
        try
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        finally
        {
            listener.Dispose();
        }
        return instruments.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Collects the EventCounters the event sources report during the window (System.Runtime, ASP.NET Core, ...).
    private static async Task<List<EventCounterReading>> CaptureEventCounters(TimeSpan wait, CancellationToken ct)
    {
        using var listener = new CounterCaptureListener();
        listener.Enable();
        await Task.Delay(wait, ct).ConfigureAwait(false);
        return listener.GetCounters();
    }
}

/// <summary>
/// EventListener that captures EventCounter values for a brief window.
/// </summary>
internal class CounterCaptureListener : EventListener
{
    private readonly Dictionary<string, EventCounterReading> _counters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _enabledSources = new();

    public void Enable()
    {
        // Will be activated when event sources are created
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        try
        {
            // Enable all event sources that might contain counters
            if (eventSource.Name.StartsWith("System.Runtime")
                || eventSource.Name.StartsWith("Microsoft-")
                || eventSource.Name.Contains("AspNetCore")
                || eventSource.Name.Contains("Http"))
            {
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
                _enabledSources.Add(eventSource.Name);
            }
        }
        catch { }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        try
        {
            // EventCounters have a specific payload structure
            if (eventData.EventName == "EventCounters" || eventData.EventName == "counter")
            {
                var payload = eventData.Payload;
                if (payload != null && payload.Count > 0)
                {
                    foreach (var item in payload)
                    {
                        if (item is System.Collections.IDictionary dict)
                        {
                            var name = dict.Contains("DisplayName") ? dict["DisplayName"]?.ToString() : "";
                            if (string.IsNullOrEmpty(name)) continue;
                            var mean = dict.Contains("Mean") ? dict["Mean"] : null;
                            var increment = dict.Contains("Increment") ? dict["Increment"] : null;
                            var displayUnits = dict.Contains("DisplayUnits") ? dict["DisplayUnits"]?.ToString() : "";

                            // Deduplicate by name, keeping the last value
                            _counters[name!] = new EventCounterReading(name!, mean ?? increment, displayUnits ?? "", eventData.EventSource.Name);
                        }
                    }
                }
            }
        }
        catch { }
    }

    public List<EventCounterReading> GetCounters() => _counters.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
}
