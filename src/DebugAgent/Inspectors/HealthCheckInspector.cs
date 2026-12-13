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
}
