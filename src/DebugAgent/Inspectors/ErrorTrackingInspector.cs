using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DebugAgents;

/// <summary>
/// Error tracking record for unhandled exceptions.
/// </summary>
public record ErrorEntry(
    DateTimeOffset Timestamp,
    string Type,
    string Message,
    string StackTrace,
    string RequestPath
);

/// <summary>
/// Static error tracker with a ring buffer (max 50 entries).
/// Call ErrorTracker.RecordError() from middleware or exception handlers.
/// </summary>
public static class ErrorTracker
{
    private const int MaxSize = 50;
    private static readonly ConcurrentQueue<ErrorEntry> _buffer = new();
    private static long _totalErrors;

    public static void RecordError(Exception ex, string path)
    {
        var entry = new ErrorEntry(
            DateTimeOffset.UtcNow,
            ex.GetType().Name,
            ex.Message,
            ex.StackTrace ?? "",
            path
        );
        _buffer.Enqueue(entry);
        while (_buffer.Count > MaxSize)
            _buffer.TryDequeue(out _);
        Interlocked.Increment(ref _totalErrors);
    }

    public static List<ErrorEntry> GetAll() => _buffer.ToList();
    public static long TotalErrors => _totalErrors;

    /// <summary>Process uptime for rate calculations.</summary>
    private static DateTimeOffset ProcessStart =>
        Process.GetCurrentProcess().StartTime;
}

/// <summary>
/// Error tracking inspector — captures and reports unhandled exceptions.
/// </summary>
public static partial class ErrorTrackingInspector
{
    [DebugTool("get_recent_errors", "Get recent unhandled exceptions captured by the agent (ring buffer, max 50)")]
    public static object GetRecentErrors()
    {
        var errors = ErrorTracker.GetAll();
        errors.Reverse();
        return new
        {
            total_captured = errors.Count,
            errors = errors.Select(e => new
            {
                timestamp = e.Timestamp.ToString("o"),
                type = e.Type,
                message = SecretMasker.RedactString(e.Message),
                stack_trace = SecretMasker.RedactString(e.StackTrace.Length > 500 ? e.StackTrace[..500] + "..." : e.StackTrace),
                request_path = SecretMasker.RedactString(e.RequestPath),
            }),
        };
    }

    [DebugTool("get_error_stats", "Get error statistics: total count, rate per minute, top error types")]
    public static object GetErrorStats()
    {
        var errors = ErrorTracker.GetAll();
        if (errors.Count == 0)
            return new { message = "No errors recorded yet", total = 0 };

        var proc = Process.GetCurrentProcess();
        var uptimeMinutes = Math.Max(1, (DateTimeOffset.UtcNow - Process.GetCurrentProcess().StartTime).TotalMinutes);

        var byType = errors
            .GroupBy(e => e.Type)
            .OrderByDescending(g => g.Count())
            .Select(g => new { error_type = g.Key, count = g.Count() })
            .ToList();

        var byPath = errors
            .GroupBy(e => e.RequestPath)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => new { path = g.Key, count = g.Count() })
            .ToList();

        var oldest = errors.Min(e => e.Timestamp);
        var newest = errors.Max(e => e.Timestamp);
        var windowMinutes = Math.Max(0.1, (newest - oldest).TotalMinutes);

        return new
        {
            total_lifetime = ErrorTracker.TotalErrors,
            in_buffer = errors.Count,
            rate_per_minute = Math.Round(errors.Count / windowMinutes, 2),
            rate_per_minute_uptime = Math.Round(ErrorTracker.TotalErrors / uptimeMinutes, 2),
            window_start = oldest.ToString("o"),
            window_end = newest.ToString("o"),
            top_error_types = byType,
            top_error_paths = byPath,
        };
    }

    // ── get_error_patterns ──────────────────────────────────────────────────────────────
    //
    // get_error_stats groups by exception type and path; this groups by what the message says once its
    // variable parts (ids, numbers, quoted values, paths) are replaced by placeholders, so that a thousand
    // "Order 42 not found" errors are one pattern. The first and last occurrence come from the ring buffer
    // (the newest 50 errors), the total from the lifetime counter.

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8,}\b")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"'(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*""")]
    private static partial Regex QuotedPattern();

    [GeneratedRegex(@"(?:/[^\s:'""]+)+|[A-Za-z]:\\[^\s'""]+")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"\b\d+(?:\.\d+)?\b")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    /// <summary>
    /// The message with its variable parts replaced: GUIDs by {guid}, long hex ids by {hex}, quoted values by
    /// {str}, file paths by {path}, numbers by {n}; whitespace collapsed. Two messages with the same
    /// pattern differ only in those parts.
    /// </summary>
    internal static string NormalizeMessage(string message)
    {
        var s = GuidPattern().Replace(message, "{guid}");
        s = HexPattern().Replace(s, "{hex}");
        s = QuotedPattern().Replace(s, "{str}");
        s = PathPattern().Replace(s, "{path}");
        s = NumberPattern().Replace(s, "{n}");
        return WhitespacePattern().Replace(s, " ").Trim();
    }

    // The first frame of the stack that is not inside the exception constructor or the BCL's throw helpers.
    internal static string SignatureOf(string stackTrace)
    {
        if (string.IsNullOrWhiteSpace(stackTrace)) return "";
        foreach (var raw in stackTrace.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("---")) continue;
            var at = line.IndexOf("at ", StringComparison.Ordinal);
            if (at < 0) continue;
            var frame = line[(at + 3)..].Trim();
            if (frame.StartsWith("System.", StringComparison.Ordinal)) continue;
            return frame.Length > 120 ? frame[..120] : frame;
        }
        return "";
    }

    [DebugTool("get_error_patterns",
        "Errors captured by ErrorTracker.RecordError grouped by message pattern (ids, numbers, quoted values and paths replaced by placeholders): per pattern the count, "
        + "first and last occurrence, an example message, the request paths it came from and a sample stack. Totals by exception type and path are in get_error_stats.")]
    public static object GetErrorPatterns()
    {
        var errors = ErrorTracker.GetAll();
        if (errors.Count == 0)
        {
            return new Dictionary<string, object?>
            {
                ["total_errors"] = ErrorTracker.TotalErrors,
                ["in_buffer"] = 0,
                ["total_patterns"] = 0,
                ["pattern_count"] = 0,
                ["patterns"] = new List<object>(),
                ["message"] = "No errors captured yet: record unhandled exceptions with ErrorTracker.RecordError(exception, requestPath) (the agent's exception middleware does this for requests it sees).",
            };
        }

        var patterns = errors
            .GroupBy(e => (e.Type, Pattern: NormalizeMessage(e.Message)))
            .Select(g =>
            {
                var ordered = g.OrderBy(e => e.Timestamp).ToList();
                var first = ordered[0];
                var last = ordered[^1];
                return new Dictionary<string, object?>
                {
                    ["pattern"] = SecretMasker.RedactString(g.Key.Pattern),
                    ["type"] = g.Key.Type,
                    ["error_name"] = g.Key.Type,
                    ["signature"] = SecretMasker.RedactString(SignatureOf(first.StackTrace)),
                    ["count"] = g.Count(),
                    ["first_seen"] = first.Timestamp.ToString("o"),
                    ["last_seen"] = last.Timestamp.ToString("o"),
                    ["example"] = SecretMasker.RedactString(first.Message),
                    ["sources"] = g.Select(e => SecretMasker.RedactString(e.RequestPath)).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList(),
                    ["sample_stack"] = SecretMasker.RedactString(first.StackTrace.Length > 500 ? first.StackTrace[..500] + "..." : first.StackTrace),
                };
            })
            .OrderByDescending(p => (int)p["count"]!)
            .ThenBy(p => (string)p["pattern"]!, StringComparer.Ordinal)
            .ToList<object>();

        return new Dictionary<string, object?>
        {
            ["total_errors"] = ErrorTracker.TotalErrors,
            ["in_buffer"] = errors.Count,
            ["total_patterns"] = patterns.Count,
            ["pattern_count"] = patterns.Count,
            ["patterns"] = patterns,
            ["message"] = ErrorTracker.TotalErrors > errors.Count
                ? $"Patterns cover the newest {errors.Count} captured errors of {ErrorTracker.TotalErrors} in total (the buffer keeps 50)."
                : null,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["buffer_size"] = 50,
                ["normalization"] = "guid -> {guid}, hex ids -> {hex}, quoted values -> {str}, paths -> {path}, numbers -> {n}, whitespace collapsed",
                ["first_last_seen_from"] = "the captured buffer (newest 50 errors)",
            },
        };
    }
}
