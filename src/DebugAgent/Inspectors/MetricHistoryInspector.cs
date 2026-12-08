namespace DebugAgents;

/// <summary>
/// Flight recorder tools: trends and time series of the metrics <see cref="MetricHistory"/>
/// samples in the background. Both are read-only; every failure is a plain result object.
/// </summary>
public static class MetricHistoryInspector
{
    [DebugTool("get_metric_history",
        "Time series of one process metric sampled by the agent's flight recorder every DEBUG_AGENT_METRICS_INTERVAL_SECONDS (default 10 s, up to 2 h kept): "
        + "rss_bytes, heap_used_bytes, cpu_percent, thread_count, open_fds, active_requests, request_rate, request_latency_ms, response_5xx_rate, response_4xx_rate, error_rate, gc_pause_ms, gc_count, threadpool_queue_length, handle_count. "
        + "Returns points (oldest first, averaged when there are more than max_points) and a summary with a trend: rising/falling when the last third of the window differs from the first third by 10% or more. "
        + "Use it to answer \"is it growing\", \"when did it start\" and \"is it getting worse\"; start with get_metric_trends to see which metric changed.")]
    public static object GetMetricHistory(
        [ToolParam("Metric name: rss_bytes, heap_used_bytes, cpu_percent, thread_count, open_fds, active_requests, request_rate, request_latency_ms, response_5xx_rate, response_4xx_rate, error_rate, gc_pause_ms, gc_count, threadpool_queue_length, handle_count")]
        string metric,
        [ToolParam("Window ending now, in minutes (default 10, capped at the retention)", Required = false)]
        double last_minutes = 10,
        [ToolParam("Max points returned; older points are averaged into buckets (default 60, max 300)", Required = false)]
        int max_points = 60)
        => MetricHistory.History(metric, last_minutes, max_points);

    [DebugTool("get_metric_trends",
        "Trends of every sampled process metric over a window: current, min, max, average, change percent and trend (rising/falling at 10%, flat), most changed first. "
        + "One call shows what is abnormal before drilling in with get_metric_history. Trends need a few minutes of samples after the agent was mounted.")]
    public static object GetMetricTrends(
        [ToolParam("Window ending now, in minutes (default 10, capped at the retention)", Required = false)]
        double last_minutes = 10)
        => MetricHistory.Trends(last_minutes);
}
