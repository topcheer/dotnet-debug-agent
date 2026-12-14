using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DebugAgents;

/// <summary>
/// Logging inspector — captures and queries recent application logs.
/// </summary>
public static class LoggingInspector
{
    [DebugTool("get_recent_logs", "Recent log entries, newest first, filtered by level, source, text and age (the M8 get_log_buffer contract under this port's name)")]
    public static object GetRecentLogs(
        [ToolParam("Entries to return, 1 to 200 (default 20)", Required = false)] int limit = 20,
        [ToolParam("Lowest level to return: debug, info, warn, error, fatal (or the .NET names Trace, Debug, Information, Warning, Error, Critical)", Required = false)] string level = "",
        [ToolParam("Only this logger: its category or a dotted prefix of it", Required = false)] string source = "",
        [ToolParam("Only entries whose message holds this text (case-insensitive)", Required = false)] string contains = "",
        [ToolParam("Only entries newer than this many seconds", Required = false)] int since_seconds = 0)
    {
        var clampedLimit = limit > 0 ? Math.Clamp(limit, 1, 200) : 20;
        var filters = new Dictionary<string, object?>
        {
            ["level"] = string.IsNullOrEmpty(level) ? null : level,
            ["source"] = string.IsNullOrEmpty(source) ? null : source,
            ["contains"] = string.IsNullOrEmpty(contains) ? null : contains,
            ["since_seconds"] = since_seconds > 0 ? since_seconds : null,
            ["limit"] = clampedLimit,
        };

        if (!AgentContext.TryGetService<InMemoryLoggerProvider>(out var provider, out var providerDisposed))
            return new Dictionary<string, object?>
            {
                ["total"] = 0,
                ["returned"] = 0,
                ["entries"] = new List<object>(),
                ["filters"] = filters,
                ["message"] = providerDisposed
                    ? "InMemoryLoggerProvider is unavailable (host service provider disposed)."
                    : "InMemoryLoggerProvider not registered: add the agent with builder.Services.AddDebugAgent() so its logger provider captures the application's logs.",
                ["error"] = providerDisposed ? null : "InMemoryLoggerProvider not registered",
            };

        var entries = provider.GetEntries();

        // The lowest level, from the contract's names or the .NET ones.
        LogLevel? minimum = ParseLevel(level);
        if (minimum.HasValue) entries = entries.Where(e => e.Level >= minimum.Value).ToList();
        if (!string.IsNullOrEmpty(source))
            entries = entries.Where(e => e.Category.Equals(source, StringComparison.OrdinalIgnoreCase)
                                         || e.Category.StartsWith(source + ".", StringComparison.OrdinalIgnoreCase)).ToList();
        if (!string.IsNullOrEmpty(contains))
            entries = entries.Where(e => e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)).ToList();
        if (since_seconds > 0)
        {
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(-since_seconds);
            entries = entries.Where(e => e.Timestamp >= cutoff).ToList();
        }

        var matching = entries.Count;
        // Break equal-timestamp ties by arrival order so newest-first is deterministic even within a tick.
        var result = entries
            .Select((entry, index) => (entry, index))
            .OrderByDescending(x => x.entry.Timestamp)
            .ThenByDescending(x => x.index)
            .Take(clampedLimit)
            .Select(x => x.entry)
            .Select(e => new
        {
            timestamp = e.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz"),
            level = e.Level.ToString(),
            source = e.Category,
            category = e.Category,
            message = SecretMasker.RedactString(e.Message),
            exception = e.Exception is null ? null : SecretMasker.RedactString(e.Exception.Message),
        }).ToList();

        return new Dictionary<string, object?>
        {
            ["total"] = provider.GetEntries().Count,
            ["returned"] = result.Count,
            ["entries"] = result,
            ["filters"] = filters,
            ["message"] = result.Count == 0
                ? (matching == 0 ? "No log entry matches these filters." : null)
                : null,
            ["dotnet"] = new Dictionary<string, object?> { ["matching"] = matching },
        };
    }

    private static LogLevel? ParseLevel(string level)
    {
        if (string.IsNullOrWhiteSpace(level)) return null;
        var name = level.Trim().ToLowerInvariant() switch
        {
            "trace" => "Trace",
            "debug" => "Debug",
            "info" or "information" => "Information",
            "warn" or "warning" => "Warning",
            "error" => "Error",
            "fatal" or "critical" => "Critical",
            "none" => "None",
            _ => level.Trim(),
        };
        return Enum.TryParse<LogLevel>(name, true, out var parsed) ? parsed : null;
    }

    [DebugTool("search_logs", "Search log entries by keyword in message or category")]
    public static object SearchLogs(
        [ToolParam("Search keyword (case-insensitive)")] string keyword,
        [ToolParam("Maximum results (default 30)")] int limit = 30
    )
    {
        var provider = AgentContext.Services?.GetService<InMemoryLoggerProvider>();
        if (provider == null)
            return new { error = "InMemoryLoggerProvider not registered" };

        var clampedLimit = Math.Clamp(limit > 0 ? limit : 30, 1, 200);
        var entries = provider.GetEntries()
            .Where(e => e.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                        e.Category.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Timestamp)
            .Take(clampedLimit)
            .Select(e => new
            {
                timestamp = e.Timestamp.ToString("HH:mm:ss.fff"),
                level = e.Level.ToString(),
                category = e.Category,
                message = SecretMasker.RedactString(e.Message),
                exception = SecretMasker.RedactString(e.Exception?.Message ?? ""),
            })
            .ToList();

        return new { keyword, total = entries.Count, entries };
    }

    [DebugTool("get_log_stats", "Get log entry statistics: count by level, categories, time range")]
    public static object GetLogStats()
    {
        var provider = AgentContext.Services?.GetService<InMemoryLoggerProvider>();
        if (provider == null)
            return new { error = "InMemoryLoggerProvider not registered" };

        var entries = provider.GetEntries();

        if (entries.Count == 0)
            return new { message = "No logs recorded yet" };

        var byLevel = entries
            .GroupBy(e => e.Level)
            .OrderBy(g => (int)g.Key)
            .Select(g => new { level = g.Key.ToString(), count = g.Count() })
            .ToList();

        var byCategory = entries
            .GroupBy(e => e.Category)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => new { category = g.Key, count = g.Count() })
            .ToList();

        var earliest = entries.Min(e => e.Timestamp);
        var latest = entries.Max(e => e.Timestamp);

        return new
        {
            total_entries = entries.Count,
            time_range = new
            {
                earliest = earliest.ToString("HH:mm:ss"),
                latest = latest.ToString("HH:mm:ss"),
                span_seconds = Math.Round((latest - earliest).TotalSeconds, 1),
            },
            by_level = byLevel,
            top_categories = byCategory,
        };
    }

    [DebugTool("get_log_levels", "Get the effective minimum log levels per category from logging configuration")]
    public static object GetLogLevels()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var loggerFactory = AgentContext.Services.GetService<ILoggerFactory>();
        if (loggerFactory == null)
            return new { error = "ILoggerFactory not available" };

        // Try to read filter rules from the factory
        var factoryType = loggerFactory.GetType();
        var filterField = factoryType.GetField("_filters", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // Since internal filter access is limited, we provide info from configuration instead
        var config = AgentContext.Services.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        var loggingSection = config?.GetSection("Logging")
            ?.Get<Dictionary<string, object>>();

        if (loggingSection != null)
        {
            return new
            {
                source = "appsettings.json Logging section",
                configuration = loggingSection,
                note = "Log levels are configured in Logging:LogLevel section of configuration",
            };
        }

        return new
        {
            source = "runtime defaults",
            levels = new
            {
                Default = "Information",
                Microsoft_AspNetCore = "Warning",
            },
            note = "Configure log levels in Logging:LogLevel section of appsettings.json",
        };
    }

    [DebugTool("set_log_level", "Set the minimum level the agent's log capture records, for one logger category or (category \"Default\") for all", Mutating = true)]
    public static object SetLogLevel(
        [ToolParam("Logger category (e.g. \"MyApp.Orders.OrderService\"), or \"Default\" for every category")] string category,
        [ToolParam("Minimum level: Trace, Debug, Information, Warning, Error or Critical")] string level)
    {
        var provider = AgentContext.Services?.GetService<InMemoryLoggerProvider>();
        if (provider == null)
            return new { error = "InMemoryLoggerProvider not registered" };

        category = category?.Trim() ?? "";
        if (category.Length == 0)
            return new { error = "category is required" };

        if (!Enum.TryParse<LogLevel>(level?.Trim() ?? "", ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            return new { error = $"invalid level \"{level}\": must be Trace, Debug, Information, Warning, Error or Critical" };

        var isDefault = category is "Default" or "*";
        provider.SetMinimumLevel(isDefault ? null : category, parsed);

        return new
        {
            category = isDefault ? "Default" : category,
            level = parsed.ToString(),
            status = "updated",
            note = "Applies to the agent's log capture only; the application's own Logging:LogLevel rules still apply.",
        };
    }
}
