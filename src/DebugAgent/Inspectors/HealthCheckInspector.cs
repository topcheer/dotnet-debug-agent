using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace DebugAgents;

/// <summary>
/// Health check inspector — runs registered health checks with a timeout and lists them without executing.
/// </summary>
public static class HealthCheckInspector
{
    /// <summary>Upper bound for executing registered health checks in <see cref="GetHealthStatus"/>.</summary>
    internal static TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(10);

    [DebugTool("get_health_status", "Run all registered health checks (10s timeout) and return the overall status with per-component details")]
    public static async Task<object> GetHealthStatus()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var healthService = AgentContext.Services.GetService<HealthCheckService>();
        if (healthService == null)
            return new { error = "HealthCheckService not registered. Add: builder.Services.AddHealthChecks()" };

        var timeout = HealthCheckTimeout;
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);

        var checkTask = healthService.CheckHealthAsync(linkedCts.Token);
        var delayTask = Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token);
        var completed = await Task.WhenAny(checkTask, delayTask).ConfigureAwait(false);
        if (completed != checkTask)
        {
            _ = checkTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (timeoutCts.IsCancellationRequested)
                return new { error = $"health checks timed out after {Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))}s" };
            return new { error = "health checks cancelled" };
        }

        HealthReport report;
        try
        {
            report = await checkTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return new { error = $"health checks timed out after {Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))}s" };
        }

        var entries = report.Entries.Select(e => new
        {
            name = e.Key,
            status = e.Value.Status.ToString(),
            duration_ms = Math.Round(e.Value.Duration.TotalMilliseconds, 1),
            description = SecretMasker.RedactString(e.Value.Description ?? ""),
            exception = SecretMasker.RedactString(e.Value.Exception?.Message ?? ""),
            tags = e.Value.Tags.ToList(),
            data = e.Value.Data.Count > 0
                ? e.Value.Data.ToDictionary(d => d.Key, d => SecretMasker.MaskIfSecret(d.Key, d.Value?.ToString() ?? ""))
                : null,
        }).ToList();

        return new
        {
            overall_status = report.Status.ToString(),
            total_duration_ms = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            components = entries,
        };
    }

    [DebugTool("get_registered_health_checks", "List all registered health checks without executing them")]
    public static object GetRegisteredHealthChecks()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var healthService = AgentContext.Services.GetService<HealthCheckService>();
        if (healthService == null)
            return new { error = "HealthCheckService not registered" };

        // Read registrations directly from HealthCheckServiceOptions (and any direct DI registrations);
        // never execute CheckHealthAsync from a tool documented as not executing checks.
        var optionsRegistrations = AgentContext.Services
            .GetService<IOptions<HealthCheckServiceOptions>>()
            ?.Value.Registrations;

        var registrations = optionsRegistrations != null && optionsRegistrations.Count > 0
            ? optionsRegistrations
            : AgentContext.Services.GetServices<HealthCheckRegistration>().ToList();

        var checks = registrations.Select(r => new
        {
            name = r.Name,
            failure_status = r.FailureStatus.ToString(),
            tags = r.Tags.ToList(),
        }).ToList();

        return new { total = checks.Count, health_checks = checks };
    }

    // ── get_health_detail (M8 contract) ────────────────────────────────────────────

    private static (List<(string Name, string FailureStatus, List<string> Tags)> Items, bool Disposed) Registrations()
    {
        var services = AgentContext.Services;
        if (services == null) return (new List<(string, string, List<string>)>(), false);
        try
        {
            var options = services.GetService<IOptions<HealthCheckServiceOptions>>()?.Value.Registrations;
            var registrations = options != null && options.Count > 0
                ? options
                : services.GetServices<HealthCheckRegistration>().ToList();
            var items = registrations
                .Select(r => (r.Name, r.FailureStatus.ToString(), r.Tags.ToList()))
                .OrderBy(r => r.Name, StringComparer.Ordinal)
                .ToList();
            return (items, false);
        }
        catch (ObjectDisposedException)
        {
            return (new List<(string, string, List<string>)>(), true);
        }
    }

    private static string Rfc3339(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    [DebugTool("get_health_detail", "Run one registered health check by name and return its status (UP, DEGRADED or DOWN), duration and data (10 s limit)")]
    public static async Task<object> GetHealthDetail([ToolParam("Name of the health check to run")] string component_name)
    {
        var (registrations, providerDisposed) = Registrations();
        var registration = registrations.FirstOrDefault(r => r.Name == component_name);
        var dotnet = new Dictionary<string, object?>
        {
            ["failure_status"] = registration == default ? null : registration.FailureStatus,
            ["tags"] = registration == default ? new List<string>() : registration.Tags,
            ["exception_type"] = null,
            ["description"] = null,
            ["registered_checks"] = registrations.Select(r => r.Name).ToList(),
        };

        Dictionary<string, object?> Answer(string? status, double? latencyMs, object? details, string? error, string? timestamp, string? message = null) =>
            new()
            {
                ["name"] = status == null && error != null && error.StartsWith("No health check", StringComparison.Ordinal) ? null : (status == null ? null : component_name),
                ["status"] = status,
                ["latency_ms"] = latencyMs,
                ["details"] = details,
                ["available"] = error != null && error.StartsWith("No health check", StringComparison.Ordinal)
                    ? registrations.Select(r => r.Name).ToList()
                    : null,
                ["error"] = error,
                ["message"] = message,
                ["timestamp"] = timestamp,
                ["dotnet"] = dotnet,
            };

        if (providerDisposed)
            return Answer(null, null, null, null, null, "Health check service is unavailable (host service provider disposed).");

        var services = AgentContext.Services;
        if (services == null)
            return Answer(null, null, null, "Service provider not available", null);

        if (!AgentContext.TryGetService<HealthCheckService>(out var healthService, out var healthDisposed))
        {
            if (healthDisposed)
                return Answer(null, null, null, null, null, "Health check service is unavailable (host service provider disposed).");
            return Answer(null, null, null, "HealthCheckService not registered. Add: builder.Services.AddHealthChecks()", null);
        }

        if (registration == default)
            return Answer(null, null, null, $"No health check registered for '{component_name}'", null);

        var timeout = HealthCheckTimeout;
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
        var ranAt = DateTimeOffset.UtcNow;
        Task<HealthReport> checkTask;
        try
        {
            checkTask = healthService!.CheckHealthAsync(predicate => predicate.Name == component_name, linkedCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return Answer(null, null, null, null, null, "Health check service is unavailable (host service provider disposed).");
        }
        var delayTask = Task.Delay(Timeout.InfiniteTimeSpan, linkedCts.Token);
        var completed = await Task.WhenAny(checkTask, delayTask).ConfigureAwait(false);
        if (completed != checkTask)
        {
            _ = checkTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (timeoutCts.IsCancellationRequested)
                return Answer(null, null, null, $"health check timed out after {Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))}s", Rfc3339(ranAt));
            return Answer(null, null, null, "health check cancelled", Rfc3339(ranAt));
        }

        HealthReport report;
        try
        {
            report = await checkTask.ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return Answer(null, null, null, null, null, "Health check service is unavailable (host service provider disposed).");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            return Answer(null, null, null, $"health check timed out after {Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))}s", Rfc3339(ranAt));
        }

        var entry = report.Entries.FirstOrDefault(e => e.Key == component_name).Value;
        var statusText = entry.Status switch
        {
            HealthStatus.Healthy => "UP",
            HealthStatus.Degraded => "DEGRADED",
            _ => "DOWN",
        };
        dotnet["description"] = entry.Description is null ? null : SecretMasker.RedactString(entry.Description);
        dotnet["exception_type"] = entry.Exception?.GetType().Name;

        // What the check produced: its data when it has any (values keep their type; the engine's egress
        // redaction masks secret keys and values on the way out), otherwise its description.
        object? details = entry.Data.Count > 0
            ? entry.Data.ToDictionary(d => d.Key, d => d.Value)
            : entry.Description is null ? null : SecretMasker.RedactString(entry.Description);

        return Answer(statusText, Math.Round(entry.Duration.TotalMilliseconds, 1), details,
            entry.Exception is null ? null : SecretMasker.RedactString(entry.Exception.Message), Rfc3339(ranAt));
    }
}
