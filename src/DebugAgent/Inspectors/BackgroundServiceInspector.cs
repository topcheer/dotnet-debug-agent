using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DebugAgents;

/// <summary>
/// Background service / hosted service inspector.
/// </summary>
public static class BackgroundServiceInspector
{
    [DebugTool("get_hosted_services", "List all registered IHostedService / BackgroundService implementations")]
    public static object GetHostedServices()
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var descriptors = ServiceDescriptorCache.Descriptors
            .Where(d => typeof(IHostedService).IsAssignableFrom(d.ServiceType))
            .ToList();

        if (descriptors.Count == 0)
            return new { message = "No IHostedService registered" };

        var services = descriptors.Select(d =>
        {
            var implType = d.ImplementationType ?? d.ServiceType;
            var isBackgroundService = implType != null && IsBackgroundService(implType);

            return new
            {
                service_type = d.ServiceType?.Name ?? "",
                implementation_type = implType?.Name ?? "Unknown",
                full_name = implType?.FullName ?? "",
                is_background_service = isBackgroundService,
                lifetime = d.Lifetime.ToString(),
            };
        }).ToList();

        return new { total = services.Count, hosted_services = services };
    }

    [DebugTool("get_background_service_detail", "Get detail about a specific background service including its fields and status")]
    public static object GetBackgroundServiceDetail([ToolParam("Service type name (partial match)")] string typeName)
    {
        if (AgentContext.Services == null)
            return new { error = "Service provider not available" };

        var match = ServiceDescriptorCache.Descriptors
            .Where(d => typeof(IHostedService).IsAssignableFrom(d.ServiceType))
            .FirstOrDefault(d => (d.ImplementationType?.Name?.Contains(typeName, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                  (d.ServiceType?.Name?.Contains(typeName, StringComparison.OrdinalIgnoreCase) ?? false));

        if (match == null)
            return new { error = $"No hosted service matching '{typeName}'" };

        var implType = match.ImplementationType ?? match.ServiceType!;

        // List public and protected instance fields/properties
        var members = new List<object>();

        foreach (var field in implType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                     .Where(f => !f.Name.StartsWith("<") && !f.Name.Contains("k__BackingField")))
        {
            var fieldType = field.FieldType;
            members.Add(new
            {
                kind = "field",
                name = field.Name,
                type = fieldType.Name,
                is_readonly = field.IsInitOnly,
            });
        }

        foreach (var prop in implType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            members.Add(new
            {
                kind = "property",
                name = prop.Name,
                type = prop.PropertyType.Name,
                is_readonly = !prop.CanWrite,
            });
        }

        // Get base class hierarchy
        var hierarchy = new List<string>();
        var current = implType;
        while (current != null && current != typeof(object))
        {
            hierarchy.Add(current.Name);
            current = current.BaseType;
        }

        return new
        {
            type = implType.FullName,
            name = implType.Name,
            inheritance_chain = hierarchy,
            is_background_service = IsBackgroundService(implType),
            members,
        };
    }

    private static bool IsBackgroundService(Type type)
    {
        var current = type;
        while (current != null && current != typeof(object))
        {
            if (current.Name == "BackgroundService") return true;
            current = current.BaseType;
        }
        return false;
    }

    // ── get_job_history (M8 contract) ──────────────────────────────────────────────
    //
    // IHostedService keeps no execution record, so the host names its jobs and records each run.

    private sealed record JobRun(DateTimeOffset StartedAt, DateTimeOffset RecordedAt, double DurationMs, bool Success, string? Error);

    private sealed class Job
    {
        // Totals count every recorded run; the history keeps only the newest MaxRunsPerJob of them.
        public int TotalRuns;
        public int Successful;
        public int Failed;
        public double TotalDurationMs;
        public readonly List<JobRun> Runs = new();
    }

    private const int MaxRunsPerJob = 500;   // the contract's largest limit
    private static readonly Dictionary<string, Job> Jobs = new(StringComparer.Ordinal);
    private static readonly object JobsGate = new();

    /// <summary>
    /// Names a scheduled or background job for <c>get_job_history</c>, so that it is reported before its first
    /// run is recorded with <see cref="RecordJobExecution"/>.
    /// </summary>
    public static void RegisterJob(string jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName)) return;
        lock (JobsGate) Jobs.TryAdd(jobName, new Job());
    }

    /// <summary>Removes a job together with its recorded runs.</summary>
    public static void UnregisterJob(string jobName)
    {
        lock (JobsGate)
        {
            ScheduledJobs.Remove(jobName);
            Jobs.Remove(jobName);
        }
    }

    /// <summary>
    /// Records one run of a job for <c>get_job_history</c>: how long it took, whether it succeeded, the error
    /// when it failed and when it started (default: now, minus the duration). The newest 500 runs are kept.
    /// </summary>
    public static void RecordJobExecution(string jobName, TimeSpan duration, bool success, string? error = null, DateTimeOffset? startedAt = null)
    {
        if (string.IsNullOrWhiteSpace(jobName)) return;
        var endedAt = DateTimeOffset.UtcNow;
        var run = new JobRun(startedAt ?? endedAt - duration, endedAt, Math.Round(Math.Max(0, duration.TotalMilliseconds), 2), success,
            error is null ? null : SecretMasker.RedactString(error));
        lock (JobsGate)
        {
            if (!Jobs.TryGetValue(jobName, out var job)) Jobs[jobName] = job = new Job();
            job.TotalRuns++;
            if (success) job.Successful++; else job.Failed++;
            job.TotalDurationMs += run.DurationMs;
            job.Runs.Add(run);
            if (job.Runs.Count > MaxRunsPerJob) job.Runs.RemoveRange(0, job.Runs.Count - MaxRunsPerJob);
        }
    }

    internal static void ResetForTests()
    {
        lock (JobsGate) { Jobs.Clear(); ScheduledJobs.Clear(); }
    }

    // ── get_scheduled_jobs ──────────────────────────────────────────────────────────────
    //
    // IHostedService has no schedule: a BackgroundService that runs every minute does so with its own timer,
    // and the schedulers that do know (Quartz triggers, Hangfire recurring jobs, PeriodicTimer loops) keep it
    // in provider-specific objects. The host names a job, says what its schedule is and, when it can, how to
    // ask for the next run; the runs themselves are recorded with RecordJobExecution as for get_job_history.

    private sealed record ScheduledJob(string Schedule, Func<DateTimeOffset?>? NextRun, DateTimeOffset RegisteredAt);

    private static readonly Dictionary<string, ScheduledJob> ScheduledJobs = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers a scheduled job for <c>get_scheduled_jobs</c>: what its schedule is, as the host writes it
    /// (a cron expression, "every 60 s", a Quartz trigger name), and optionally how to ask for the next run
    /// (for example <c>() =&gt; trigger.GetNextFireTimeUtc()</c> for Quartz, <c>null</c> when the scheduler
    /// cannot say). The job is also registered for <c>get_job_history</c>; record its runs with
    /// <see cref="RecordJobExecution"/>.
    /// </summary>
    public static void RegisterScheduledJob(string jobName, string schedule, Func<DateTimeOffset?>? nextRun = null)
    {
        if (string.IsNullOrWhiteSpace(jobName)) return;
        lock (JobsGate)
        {
            Jobs.TryAdd(jobName, new Job());
            ScheduledJobs[jobName] = new ScheduledJob(schedule ?? "", nextRun, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Removes a scheduled job together with its recorded runs.</summary>
    public static void UnregisterScheduledJob(string jobName)
    {
        lock (JobsGate)
        {
            ScheduledJobs.Remove(jobName);
            Jobs.Remove(jobName);
        }
    }

    [DebugTool("get_scheduled_jobs",
        "The jobs the host registered with BackgroundServiceInspector.RegisterScheduledJob: schedule (as the host writes it), next run (from the scheduler when the registration can ask it), "
        + "last run, last status, last error and run count from RecordJobExecution. IHostedService carries no schedule; get_hosted_services lists the hosted services.")]
    public static object GetScheduledJobs()
    {
        List<(string Name, ScheduledJob Job, Job Runs)> jobs;
        lock (JobsGate)
        {
            jobs = ScheduledJobs
                .OrderBy(j => j.Key, StringComparer.Ordinal)
                .Select(j => (j.Key, j.Value, Jobs.TryGetValue(j.Key, out var runs) ? runs : new Job()))
                .ToList();
        }

        var now = DateTimeOffset.UtcNow;
        var entries = jobs.Select(j =>
        {
            DateTimeOffset? nextRun = null;
            string? nextRunNote = null;
            if (j.Job.NextRun == null)
                nextRunNote = "The registration gave no way to ask for the next run (pass nextRun to RegisterScheduledJob, e.g. the Quartz trigger's GetNextFireTimeUtc()).";
            else
            {
                try { nextRun = j.Job.NextRun(); }
                catch (Exception ex) { nextRunNote = $"Asking the scheduler for the next run failed: {ex.Message}"; }
            }
            var last = j.Runs.Runs.Count > 0 ? j.Runs.Runs[^1] : null;
            return new Dictionary<string, object?>
            {
                ["name"] = j.Name,
                ["schedule"] = j.Job.Schedule,
                ["next_run"] = nextRun?.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz"),
                ["next_run_in_seconds"] = nextRun == null ? null : Math.Round((nextRun.Value - now).TotalSeconds),
                ["next_run_note"] = nextRunNote,
                ["last_run"] = last is null ? null : Rfc3339(last.StartedAt),
                ["last_status"] = last is null ? null : last.Success ? "success" : "failed",
                ["last_error"] = last?.Error,
                ["last_duration_ms"] = last?.DurationMs,
                ["runs"] = j.Runs.TotalRuns,
                ["successful"] = j.Runs.Successful,
                ["failed"] = j.Runs.Failed,
                ["status"] = last is null ? "never_run" : (last.Success ? "idle" : "failed"),
                ["registered_at"] = Rfc3339(j.Job.RegisteredAt),
                ["service_type"] = HostedServiceTypeOf(j.Name),
            };
        }).ToList<object>();

        var hostedCount = ServiceDescriptorCache.Descriptors.Count(d => typeof(IHostedService).IsAssignableFrom(d.ServiceType));
        string? message = null;
        List<string>? unscheduled = null;
        if (jobs.Count == 0)
        {
            message = hostedCount == 0
                ? "No scheduled job registered: name one with BackgroundServiceInspector.RegisterScheduledJob(name, schedule, nextRun) and record its runs with RecordJobExecution."
                : $"No scheduled job registered although {hostedCount} IHostedService are: IHostedService carries no schedule, so name the timed ones with BackgroundServiceInspector.RegisterScheduledJob(name, schedule, nextRun) and record their runs with RecordJobExecution.";
            unscheduled = ServiceDescriptorCache.Descriptors
                .Where(d => typeof(IHostedService).IsAssignableFrom(d.ServiceType))
                .Select(d => (d.ImplementationType ?? d.ServiceType)?.FullName ?? "")
                .Where(n => n.Length > 0)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        return new Dictionary<string, object?>
        {
            ["count"] = entries.Count,
            ["job_count"] = entries.Count,
            ["jobs"] = entries,
            ["message"] = message,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["hosted_service_count"] = hostedCount,
                ["hosted_services_without_schedule"] = unscheduled,
                ["now"] = Rfc3339(now),
                ["schedule_source"] = "BackgroundServiceInspector.RegisterScheduledJob (IHostedService has no schedule of its own)",
            },
        };
    }

    private static string Rfc3339(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz");

    [DebugTool("get_job_history", "Recent runs of the jobs the host registered with BackgroundServiceInspector.RegisterJob and recorded with RecordJobExecution: start, duration, success, error (IHostedService keeps no execution record of its own)")]
    public static object GetJobHistory(
        [ToolParam("Only this job; omitted: every job", Required = false)] string? job_name = null,
        [ToolParam("History entries per job, 1 to 500 (default 50)", Required = false)] int limit = 50)
    {
        var clamped = limit > 0 ? Math.Clamp(limit, 1, 500) : 50;

        List<(string Name, Job Job)> jobs;
        lock (JobsGate)
        {
            jobs = Jobs
                .Where(j => string.IsNullOrEmpty(job_name) || j.Key == job_name)
                .OrderBy(j => j.Key, StringComparer.Ordinal)
                .Select(j => (j.Key, j.Value))
                .ToList();
        }

        var unknownName = !string.IsNullOrEmpty(job_name) && jobs.Count == 0 && Jobs.Count > 0;

        var (hostState, hostDisposed) = HostedServiceState();
        var entries = jobs.Select(j =>
        {
            var ordered = j.Job.Runs.OrderByDescending(r => r.RecordedAt).ToList();
            var last = ordered.FirstOrDefault();
            return new Dictionary<string, object?>
            {
                ["job_name"] = j.Name,
                ["total_runs"] = j.Job.TotalRuns,
                ["successful"] = j.Job.Successful,
                ["failed"] = j.Job.Failed,
                ["avg_duration_ms"] = j.Job.TotalRuns > 0 ? Math.Round(j.Job.TotalDurationMs / j.Job.TotalRuns, 2) : null,
                ["last_run"] = last is null ? null : Rfc3339(last.StartedAt),
                ["last_status"] = last is null ? null : last.Success ? "success" : "failed",
                ["last_error"] = last?.Error,
                ["history"] = ordered.Take(clamped).Select(r => new
                {
                    started_at = Rfc3339(r.StartedAt),
                    duration_ms = r.DurationMs,
                    status = r.Success ? "success" : "failed",
                    error = r.Error,
                }).ToList(),
                ["service_type"] = HostedServiceTypeOf(j.Name),
                ["state"] = hostState,
            };
        }).ToList();

        string? message = null;
        if (Jobs.Count == 0)
        {
            message = hostDisposed
                ? "Host service provider is unavailable (disposed) and no job runs are recorded: name your jobs with BackgroundServiceInspector.RegisterJob(name) and record each run with RecordJobExecution(name, duration, success, error)."
                : "No job recorded: name your jobs with BackgroundServiceInspector.RegisterJob(name) and record each run with RecordJobExecution(name, duration, success, error).";
        }
        else if (hostDisposed)
        {
            message = "Host service provider is unavailable (disposed); returning recorded job runs without live host state.";
        }

        return new Dictionary<string, object?>
        {
            ["job_count"] = entries.Count,
            ["jobs"] = entries,
            ["available"] = unknownName ? Jobs.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() : null,
            ["error"] = unknownName ? $"No job named '{job_name}'" : null,
            ["message"] = message,
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["service_type"] = jobs.Count == 1 ? HostedServiceTypeOf(jobs[0].Name) : null,
                ["state"] = hostState,
            },
        };
    }

    // The registered IHostedService whose type is named like the job, or null.
    private static string? HostedServiceTypeOf(string jobName)
    {
        var match = ServiceDescriptorCache.Descriptors
            .Where(d => typeof(IHostedService).IsAssignableFrom(d.ServiceType))
            .Select(d => d.ImplementationType ?? d.ServiceType)
            .FirstOrDefault(t => t != null && (t.Name == jobName || t.FullName == jobName));
        return match?.FullName;
    }

    // Started once the host application has started, Stopped once it is stopping or stopped; null without a host
    // or once the host's service provider has been disposed.
    private static (string? State, bool Disposed) HostedServiceState()
    {
        if (!AgentContext.TryGetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(out var lifetime, out var disposed))
            return (null, disposed);
        try
        {
            if (lifetime!.ApplicationStopping.IsCancellationRequested || lifetime.ApplicationStopped.IsCancellationRequested) return ("Stopped", false);
            if (lifetime.ApplicationStarted.IsCancellationRequested) return ("Started", false);
            return (null, false);
        }
        catch (ObjectDisposedException)
        {
            return (null, true);
        }
    }
}
