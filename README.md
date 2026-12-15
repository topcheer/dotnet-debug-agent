# .NET Debug Agent

An AI-powered runtime debugging agent that embeds directly into your ASP.NET Core application. Add one package reference, configure an LLM key, and chat with your live app at `/agent` to inspect DI services, configuration, health checks, logs, EF Core, cache, endpoints, memory, GC, and much more.

[![NuGet](https://img.shields.io/nuget/v/DebugAgent.svg)](https://www.nuget.org/packages/DebugAgent/)
![Tools](https://img.shields.io/badge/tools-99-blue)
![Inspectors](https://img.shields.io/badge/inspectors-33-green)
![.NET](https://img.shields.io/badge/.NET-8.0%2B-512BD4)
![NuGet](https://img.shields.io/badge/NuGet-DebugAgent-004880)

## Version Support

| .NET Version | Type | Status |
|-------------|------|--------|
| 6.0 (EOL)   | LTS  | Not supported |
| 7.0 (EOL)   | STS  | Not supported |
| 8.0         | LTS  | Minimum supported |
| 9.0         | STS  | Supported |
| 10.0        | STS  | Supported |

> Multi-targets `net8.0;net9.0;net10.0`. Uses C# 12 features (primary constructors, raw string literals). `RollForward: LatestMajor` ensures compatibility with future versions.

## Add it with an AI coding agent

Paste the prompt below into your coding agent (Claude Code, Codex, Cursor, ggcode, Copilot, ...).
It is self-contained: the agent detects your framework, mounts the debug agent, keeps secrets in the
environment, verifies the build and reports back.

```text
Integrate the .NET debug agent (NuGet package DebugAgent) into this repository. Full docs: https://github.com/topcheer/dotnet-debug-agent#quick-start

Steps:
1. Find the web project (Program.cs, ASP.NET Core, minimal APIs or controllers).
2. Add the latest release: dotnet add <project> package DebugAgent
3. Register and map the agent: builder.Services.AddDebugAgent(); and after builder.Build(): app.MapDebugAgent(); (the UI is served at /agent).
4. Recommended: wrap request handling with using var scope = HttpRequestTracker.BeginRequest(method, path, clientIp) and call scope.Complete(status) when the response finishes so in-flight and slow requests are visible.
5. Document the configuration without values: LLM_API_KEY (or DEBUG_AGENT__LLM__API_KEY, DEBUG_AGENT__LLM__BASE_URL, DEBUG_AGENT__LLM__MODEL) and DEBUG_AGENT_API_KEY for reachable environments, plus DEBUG_AGENT__RUNTIME_TOGGLE (or DEBUG_AGENT_RUNTIME_TOGGLE) and DEBUG_AGENT_ENABLED_FILE (optional, the runtime on/off switch - only if I ask for it). If the project already sets DEBUG_AGENT__LLM__ keys in appsettings, keep them and only add what is missing.
Constraints:
- Configuration comes from environment variables only. Never hard-code keys and never commit secrets.
- Do not change application behaviour, existing routes or middleware order beyond mounting the agent.
- The agent has no authentication by default; that is only acceptable on localhost. Document DEBUG_AGENT_API_KEY (required on the UI and every /agent/api/* route) and DEBUG_AGENT_ENABLED=false for any reachable environment and do not weaken either.
- Leave DEBUG_AGENT_ALLOW_MUTATING_TOOLS off: troubleshooting stays read-only unless I opt in.
- Leave the runtime switch alone unless I ask for it: DEBUG_AGENT__RUNTIME_TOGGLE opts into the switch (DebugAgents.RuntimeSwitch.Enabled = false from the application, or a switch file at DEBUG_AGENT_ENABLED_FILE). The switch has no HTTP endpoint - do not add one.
Finish by running the project's build and tests, then report: the files you changed, the environment variables I must set (names only), and the chat UI URL.
```

## Quick Start

### 1. Add the agent to your project
```bash
dotnet add <your-web-project> package DebugAgent
```
The package is published on NuGet ([DebugAgent](https://www.nuget.org/packages/DebugAgent));
to pin it in the project file:
```xml
<PackageReference Include="DebugAgent" Version="0.14.1" />
```

### 2. Register and map the agent

```csharp
// Program.cs
using DebugAgents;

var builder = WebApplication.CreateBuilder(args);

// One line to register services
builder.Services.AddDebugAgent();

var app = builder.Build();

// One line to map endpoints
app.MapDebugAgent();

app.Run();
```

### 3. Set your LLM API key

```bash
# OpenAI
export OPENAI_API_KEY="sk-..."

# Or any OpenAI-compatible endpoint
export DEBUG_AGENT__LLM__API_KEY="your-key"
export DEBUG_AGENT__LLM__BASE_URL="https://api.openai.com/v1"
export DEBUG_AGENT__LLM__MODEL="gpt-4o"
```

### 4. Run and chat

```bash
dotnet run
# Open the URL printed in the console ("Now listening on: ...") followed by /agent.
# The port comes from Properties/launchSettings.json, for example http://localhost:5007/agent.
# To pin the port instead:
dotnet run --urls http://localhost:5000    # then open http://localhost:5000/agent
```

The LLM settings from step 3 are read from environment variables by the one-line
`AddDebugAgent()` registration. To bind them from `appsettings.json` instead (section
`DebugAgent:Llm`), register with the configuration: `builder.Services.AddDebugAgent(builder.Configuration)` -
environment variables still override the file values.

## Inspectors & Tools (99 tools across 33 inspectors)

**96 read-only tools** are offered to the model; the 3 mutating ones (`trigger_gc`, `set_log_level`,
`clear_cache`) are hidden and refused until `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`.

### DI Container (ServiceCollectionInspector)

Inspect the `Microsoft.Extensions.DependencyInjection` container — the heart of every ASP.NET Core app.

| Tool | Description |
|------|-------------|
| `get_registered_services` | List all DI registrations with service type, implementation, and lifetime |
| `get_service_count` | Count services by lifetime (Singleton/Scoped/Transient) and namespace |
| `get_service_detail` | Get registration details for a specific service type |
| `resolve_service` | Attempt to resolve a service and report its actual runtime type |

### Configuration (ConfigurationInspector)

Inspect `Microsoft.Extensions.Configuration` — the unified config system (appsettings.json, env vars, CLI, etc.).

| Tool | Description |
|------|-------------|
| `get_configuration_sources` | List all configuration providers (JSON, env, CLI, etc.) |
| `get_config_sources` | Where every configuration key's value comes from: per key the winning source (`env`, `file`, `override`, `default`, `unknown`), from the stack of providers — the last provider that has a key wins; keys the application set itself are listed before environment variables, at most 300 per configuration (totals in `dotnet.configurations`). Every `IConfiguration` of the host is reported; a configuration built outside the service provider is added with `ConfigurationInspector.RegisterConfiguration(name, IConfiguration)` |
| `get_configuration_keys` | List all config keys and values (secrets automatically masked) |
| `get_configuration_value` | Get a specific key's value and which provider it comes from |

### HTTP Endpoints (EndpointInspector)

Inspect ASP.NET Core endpoint routing — all registered routes from controllers and minimal APIs.

| Tool | Description |
|------|-------------|
| `get_endpoints` | List all registered HTTP endpoints (path, method, display name) |
| `get_routes` | Every route the application registered in one list: `path` (the pattern as written, `/users/{id}`), `methods` (upper case, empty for any method), `name` (endpoint or route name, `controller.action`, or the handler method of a named method; null for a lambda), `framework: aspnetcore` |
| `get_endpoint_detail` | Get metadata for endpoints matching a path pattern |

### Health Checks (HealthCheckInspector)

Run and inspect `Microsoft.Extensions.Diagnostics.HealthChecks`.

| Tool | Description |
|------|-------------|
| `get_health_status` | Run all health checks and return per-component status with timing |
| `get_registered_health_checks` | List all registered health checks without executing them |
| `get_health_detail` | Run one registered health check by name: status (`UP`, `DEGRADED`, `DOWN`), duration, the data it produced, 10 s limit; an unknown name answers with `error` and the registered names |

### Logging (LoggingInspector)

Query recent application logs captured by the built-in in-memory ring buffer (500 entries).

| Tool | Description |
|------|-------------|
| `get_recent_logs` | Get recent log entries, newest first (filter by `level`, `source`, `contains`, `since_seconds`, `limit`; default 20 entries) |
| `search_logs` | Search log messages by keyword |
| `get_log_stats` | Log statistics: count by level, top categories, time range |
| `get_log_levels` | Show configured log levels per category |
| `set_log_level` | Set the minimum level the agent's log capture records, per category or for all *(mutating: hidden unless `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`)* |

### EF Core (EfCoreInspector)

Inspect Entity Framework Core `DbContext` registrations, entities, providers, and migrations. Uses reflection — no hard EF Core dependency.

| Tool | Description |
|------|-------------|
| `get_db_contexts` | List all registered DbContext types |
| `get_db_context_info` | Get entity types, provider, and connection for a DbContext |
| `get_db_migrations` | List applied and pending migrations for all DbContexts |
| `get_migration_history` | Applied migrations per DbContext in EF's order (`history` entries with `version`); `applied_at`, `duration` and `current` are null because EF Core's `__EFMigrationsHistory` stores migration IDs only — the `dotnet.note` says so |
| `get_db_connection_stats` | Get connection state, provider, and database info |

### Connection Pools (ConnectionPoolInspector)

ADO.NET exposes no pool counters, so the host registers its pools with `ConnectionPoolInspector.RegisterPool(name, provider, snapshot)` and times acquisitions and checkouts with `RecordAcquire`, `RecordCheckout` and `RecordReturn`; a pool nothing was recorded for reports `null` figures and a `message` saying how to register.

| Tool | Description |
|------|-------------|
| `detect_pool_leaks` | Heuristic leak check of each registered pool: connections held longer than `threshold_seconds` (default 30), a pool at capacity with requests waiting, no idle connections |
| `get_pool_wait_stats` | How long requests waited for a connection from each registered pool: samples, average, P95, maximum, timeouts, requests waiting |
| `get_pool_details` | Size, in use, idle and waiting connections per registered pool from the driver snapshot, with wait count, total/average/P95 wait, timeouts, `utilization_pct` and `idle_pct`; without a snapshot `in_use` is the checkouts not yet returned; `max_idle_closed` and `max_lifetime_closed` are null (no ADO.NET provider reports them through a common API) |

### Memory Cache (CacheInspector)

Inspect `IMemoryCache` contents via reflection.

| Tool | Description |
|------|-------------|
| `get_cache_keys` | List all keys in the in-memory cache |
| `get_cache_stats` | Get cache entry count and internal statistics |
| `get_cache_value` | Get the value of a specific cache key |
| `clear_cache` | Remove every entry from the application's `IMemoryCache` *(mutating: hidden unless `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`)* |

### Background Services (BackgroundServiceInspector)

Inspect `IHostedService` / `BackgroundService` implementations. `IHostedService` carries no schedule, so a job that runs on a timer is named with `BackgroundServiceInspector.RegisterScheduledJob(name, schedule, nextRun)` — `schedule` as the host writes it (a cron expression, `every 60 s`, a Quartz trigger name) and `nextRun` an optional function asking the scheduler for the next run (for example `() => trigger.GetNextFireTimeUtc()`); its runs are recorded with `RecordJobExecution`.

| Tool | Description |
|------|-------------|
| `get_hosted_services` | List all registered hosted services |
| `get_scheduled_jobs` | The jobs registered with `RegisterScheduledJob`: schedule, next run (from the scheduler when the registration can ask it, else null with a note), last run, last status and error, last duration, run counts; without a registered job it says so and lists the hosted services that have no schedule |
| `get_background_service_detail` | Get fields, properties, and inheritance chain for a service |
| `get_job_history` | Recent runs of the jobs the host named with `BackgroundServiceInspector.RegisterJob` and recorded with `RecordJobExecution`: start, duration, success, error; totals count every run, the history keeps the newest 500 (`IHostedService` has no execution record of its own) |

### System (SystemInfoInspector)

Host, operating system, CPU, memory and load average in one answer — the figures the BCL does not expose are read from procfs (Linux), `sysctl`/`getloadavg` (macOS) and `GlobalMemoryStatusEx` (Windows), and are null where the platform has none.

| Tool | Description |
|------|-------------|
| `get_system_info` | `hostname`, `os`, `arch`, `cpu_count`, `cpu_model`, `total_memory_gb`, `free_memory_gb` (null on macOS: the BCL exposes no free-memory figure), `load_average` (1/5/15 minutes; null on Windows), `system_uptime`, `process_uptime_seconds`; `message` (and `dotnet.note`) names every figure that is null and why, null when all are present. Process, runtime and disk details stay in `get_process_info`, `get_runtime_info`, `get_disk_usage` |

### Threads (ThreadSummaryInspector)

The OS threads of the process through `System.Diagnostics.ProcessThread` (the BCL enumerates no managed threads).

| Tool | Description |
|------|-------------|
| `get_thread_summary` | `total_threads`, `thread_states` (count per state: Running, Wait, Ready, ...), up to 100 `threads` with `id`, `state`, `wait_reason`, `start_time`, `threads_truncated`; `name` and `daemon` are null (OS threads carry no managed name or background flag) and `peak_threads` is null (the runtime keeps no peak); thread-pool figures are in `get_threadpool_stats` |

### .NET Runtime (RuntimeInspector)

Inspect CLR runtime: memory, GC, thread pool, and process info.

| Tool | Description |
|------|-------------|
| `get_thread_pool_info` | Thread pool worker and IO threads, queue length |
| `get_threadpool_stats` | Thread-pool state in constant time: worker and I/O threads (max, min, available, busy), live threads, queued and completed work items, queue depth |
| `get_process_info` | Process ID, uptime, CPU, thread count |
| `trigger_gc` | Trigger garbage collection and show before/after comparison *(mutating: hidden unless `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`)* |
| `get_disk_usage` | Get disk usage for current working directory |
| `get_environment_variables` | List environment variables (potential secrets masked) |
| `get_memory_stats` | Get .NET memory statistics: GC, working set, managed heap |
| `get_gc_stats` | Garbage collector statistics: collections per generation, live heap size, heap size per generation, fragmentation, pinned objects (`pause_total_ms` and `last_gc` are null on .NET) |
| `get_runtime_info` | Get .NET runtime info: version, framework, GC mode |

### HTTP Requests (HttpInspector)

Track HTTP requests passing through the middleware pipeline.

| Tool | Description |
|------|-------------|
| `get_recent_requests` | Recent HTTP requests (method, path, status, duration) |
| `get_active_requests` | HTTP requests in flight right now, oldest first, with age; only requests wrapped with `HttpRequestTracker.BeginRequest` are tracked |
| `get_slow_requests` | Slowest HTTP requests (at most 20), optionally only those at or above `threshold_ms` |
| `get_request_stats` | Request statistics: count by status code, avg duration |
| `get_error_requests` | Requests with 4xx/5xx status codes |

The tracker only sees requests your app reports. Wrap handlers with
`HttpRequestTracker.BeginRequest` (tracks the request while it runs, then records it
with its real duration) or call `HttpRequestTracker.Record` yourself:

```csharp
var scope = HttpRequestTracker.BeginRequest(request.Method, request.Path, clientIp);
try
{
    await next(); // run the handler
}
finally
{
    scope.Complete(response.StatusCode); // idempotent: a second call records nothing
}
```

`get_active_requests` takes `limit` (default 20) and `min_duration_ms` (only requests in
flight for at least this long). `total` and `oldest_age_ms` always cover every in-flight
request, even when the list is filtered.

### Security (SecurityInspector)

Inspect authentication, authorization policies, and CORS configuration.

| Tool | Description |
|------|-------------|
| `get_auth_config` | Get authentication configuration (schemes, handlers, default scheme) |
| `get_authorization_policies` | List all authorization policies and their requirements |
| `get_cors_config` | Get CORS policy details (allowed origins, methods, headers) |

### User Sessions (SessionInspector)

ASP.NET Core's `ISession` is per-request and its built-in stores cannot enumerate sessions, so the host registers a view of its store with `SessionInspector.RegisterSessionStore(name, store)` (`ISessionStoreInspector`: `ListSessions`, `CountSessions`); session IDs are reported as a `sha256:` hash prefix that the agent's redaction leaves visible.

| Tool | Description |
|------|-------------|
| `get_active_sessions` | Active user sessions from the registered session stores: per store the active count and the sessions (hashed ID, user, created, expires); `message` says how to register when nothing is |

### Error Tracking (ErrorTrackingInspector)

Track and analyze recent application errors and exception statistics.

| Tool | Description |
|------|-------------|
| `get_recent_errors` | Get recent unhandled exceptions and error-level events |
| `get_error_stats` | Aggregate error statistics (count by type, frequency, trends) |
| `get_error_patterns` | Errors captured with `ErrorTracker.RecordError` grouped by message pattern (ids, numbers, quoted values and paths replaced by `{guid}`, `{hex}`, `{str}`, `{path}`, `{n}`): per pattern the count, first and last occurrence, an example, the request paths and a sample stack; covers the newest 50 captured errors |

### Locks & Concurrency (LockInspector)

Diagnose thread pool starvation, lock contention, and async state issues.

| Tool | Description |
|------|-------------|
| `get_thread_pool_starvation` | Detect thread pool starvation indicators and queue depth |
| `get_lock_contention` | Get lock contention statistics and contention rate |
| `get_async_state` | Inspect async state machine details and pending continuations |
| `detect_deadlock` | Find threads deadlocked on locks, from the locks the host registered (`LockInspector.RegisterLock`) and the waits and ownership it recorded; `detection` is `unavailable` when nothing is registered, `heuristic` otherwise (no in-process stack walking on .NET) |

### Feature Flags (FeatureFlagInspector)

Inspect and evaluate feature flags at runtime.

| Tool | Description |
|------|-------------|
| `get_feature_flags` | List all registered feature flags and their current state |
| `evaluate_flag` | Evaluate a specific feature flag for a given context |

### Endpoint Testing (EndpointTestingInspector)

Test endpoints directly from within the running application.

| Tool | Description |
|------|-------------|
| `test_endpoint` | Send a test request to an endpoint and get the response |
| `batch_test_endpoints` | Run multiple endpoint tests in a single batch |
| `get_endpoint_coverage` | Get endpoint test coverage report (tested vs untested) |

### Metrics (MetricsInspector)

Inspect system-level metrics, custom counters, and event counters.

| Tool | Description |
|------|-------------|
| `get_system_metrics` | Get system-level metrics (CPU, memory, GC, throughput) |
| `get_custom_counters` | List all custom performance counters registered in the app |
| `get_event_counters` | Get EventCounters data (runtime and custom event sources) |
| `get_metric_value` | Current value of one metric by name (case-insensitive), searched in the flight recorder (`rss_bytes`, `thread_count`, ...), `System.Diagnostics.Metrics` instruments and EventCounters: `matches` with `source`, `type`, `unit`, `value`; when nothing matches, `available_metrics` lists every name seen |

### Metric History (MetricHistoryInspector)

The flight recorder. A sampler takes one sample of a fixed set of process metrics every
`DEBUG_AGENT_METRICS_INTERVAL_SECONDS` seconds (default 10) from the moment the agent is mounted,
keeps the last **720 samples** (2 h at the default; `retention_minutes = interval * 12`) and
serves them read-only, so the model can answer "is it growing", "when did it start" and
"is it getting worse" instead of only "how is it right now". The request and error rates come
from cumulative counters in `HttpRequestTracker` / `ErrorTracker`, so they never depend on the
ring buffers' capacity. Both tools are read-only and observation never changes how the host
fails: a collector that throws has its sample dropped and the loop continues.

| Tool | Description |
|------|-------------|
| `get_metric_trends` | Trends of every sampled metric over a window (`last_minutes`, default 10, capped at the retention): current, min, max, average, change percent and trend (rising/falling at 10%, flat), most changed first; metrics the runtime cannot measure are listed in `unavailable_metrics` |
| `get_metric_history` | Time series of one metric: points oldest first (`[ts_unix_ms, value]`, averaged into `max_points` buckets, default 60, max 300) plus a summary with the same trend |

Metrics sampled on .NET (names, kinds, units and meanings are shared verbatim with the other
debug-agent ports; `gauge` values are measured at the sample, `per_interval` values describe the
interval that ended at the sample):

| Metric | Kind | Unit | Source and meaning |
|--------|------|------|-------------------|
| rss_bytes | gauge | bytes | `Process.WorkingSet64`: resident set size |
| heap_used_bytes | gauge | bytes | `GC.GetTotalMemory(false)`: bytes allocated on the managed heap |
| cpu_percent | per_interval | percent_of_one_core | `Process.TotalProcessorTime` delta; 100 = one full core, can exceed 100; like every `per_interval` metric it has no value for the first sample (no predecessor) |
| thread_count | gauge | count | `Process.Threads.Count`: OS threads |
| open_fds | gauge | count | entries in `/proc/self/fd`; **null on macOS and Windows**, which have no cheap source (`handle_count` is the equivalent on Windows, and the same number on Linux) |
| active_requests | gauge | count | requests in flight between `HttpRequestTracker.BeginRequest` and `Complete` (0 when nothing is wrapped) |
| request_rate | per_interval | per_second | requests recorded by the tracker per second |
| request_latency_ms | per_interval | ms | average duration of the requests completed in the interval; `null` when none completed |
| response_5xx_rate | per_interval | per_second | 5xx responses recorded by the tracker per second |
| response_4xx_rate | per_interval | per_second | 4xx responses recorded by the tracker per second |
| error_rate | per_interval | per_second | exceptions captured by `ErrorTracker.RecordError` per second (not 5xx) |
| gc_pause_ms | per_interval | ms | total GC pause time; approximate, see below |
| gc_count | gauge | count | sum of `GC.CollectionCount(gen)` since the agent was mounted |
| threadpool_queue_length | gauge | count | `ThreadPool.PendingWorkItemCount` (.NET-specific) |
| handle_count | gauge | count | `Process.HandleCount` (.NET-specific): Windows handles, Linux file descriptors; **null on macOS**, where the runtime reports no count |

`gc_pause_ms` is approximate: no supported runtime exposes a cumulative pause counter, so the
runtime's cumulative pause percentage (`GCMemoryInfo.PauseTimePercentage`, updated when a GC
completes) is converted to milliseconds with the process uptime each time a GC completes. An
interval without a GC reports `0`.

**Trend rule** (identical in every port): take the non-null values of the window in order,
`k = n / 3` (integer division), compare the mean of the first `k` values with the mean of the last
`k` values (with `k == 0`, the first and the last value). Both zero -> `flat`, change `0`. First
mean zero -> `rising` with `change_percent: null` and the note "was zero at the start of the
window". Otherwise `change_percent = (lastMean - firstMean) / abs(firstMean) * 100` (4 decimals):
`>= 10` -> `rising`, `<= -10` -> `falling`, else `flat`; no value -> `unknown`.

Both tools add a `note` when one of these applies:

- fewer than three samples in the window: `only N sample(s) in the window: trends become meaningful after a few minutes`
- the oldest retained sample is younger than 120 s: `history covers only N s since the agent was mounted: start-up effects can dominate trends`
- `get_metric_history` only, no value in the window: `no value in the window: <description>`

### File Handles (FileHandleInspector)

Monitor open file handles and handle limits.

| Tool | Description |
|------|-------------|
| `get_handle_count` | Get current count of open OS handles (files, sockets, pipes) |
| `get_handle_limit` | Get the maximum handle limit and current utilization |

### Resource Limits Inspector (ResourceLimitsInspector)

Answers "is this process starved?" - the first thing to check for latency in Kubernetes.
Reads the cgroup (v2 and v1) CPU / memory / pids limits, CPU throttling, OOM kills and
pressure stall info, and lists the host's TCP socket states. All read-only.

| Tool | Description |
|------|-------------|
| `get_resource_limits` | CPU/memory/pids limits of this process's cgroup (container quota), CPU throttling, OOM kills, pressure stall info and the open-files rlimit, with headroom warnings |
| `get_tcp_connection_states` | TCP sockets of the host by state (ESTABLISHED, CLOSE_WAIT, TIME_WAIT, ...) and the busiest remote endpoints; CLOSE_WAIT growth signals a connection leak |

Container limits come from `/proc/self/cgroup` (cgroup v1 and v2); outside a cgroup
`available` is `false` and `reason` explains why. `rlimits` is always `null` in this port
(there is no managed API for the open-files limit; use `get_handle_limit` instead).
`get_tcp_connection_states` takes `limit` (max remote endpoints, default 10) and reports
`available: false` with a `reason` instead of "0 connections" when the OS hides its TCP table.

### Outbound HTTP (OutboundHttpInspector)

Track outbound HTTP calls made by the application.

| Tool | Description |
|------|-------------|
| `get_outbound_http_summary` | Summary of outbound HTTP calls (hosts, methods, status codes) |
| `get_outbound_http_errors` | Outbound HTTP calls that resulted in errors or timeouts |

### Redis (RedisInspector)

Inspect Redis connection info and connection pool statistics.

| Tool | Description |
|------|-------------|
| `get_redis_info` | Get Redis server info (version, memory, connected clients) |
| `get_redis_pool_stats` | Get Redis connection pool stats (pool size, utilization) |
| `get_redis_latency` | Redis PING latency per client (min, avg, max over 1 to 50 samples, 2 s per PING, 10 s in total) for the clients registered with `RedisInspector.RegisterRedisClient` or the `IConnectionMultiplexer` in DI |

### WebSockets (WebSocketInspector)

Monitor active WebSocket connections and statistics.

| Tool | Description |
|------|-------------|
| `get_ws_connections` | List active WebSocket connections (path, duration, remote IP) |
| `get_ws_stats` | WebSocket statistics (total connections, messages sent/received) |

### CPU Profiler (CpuProfileInspector)

Profile CPU usage and identify hot paths in managed code.

| Tool | Description |
|------|-------------|
| `start_cpu_profile` | Start process-wide CPU sampling across all managed threads via EventPipe (returns immediately, auto-stops after 1–120s) |
| `stop_cpu_profile` | Stop the running CPU profile (or read the last finished one) and return top functions |
| `get_top_functions` | Get top functions from the last CPU profile (sort by `total`, `self`, `samples`, or `calls`; limit 1–200) |
| `get_alloc_profile` | Allocation sites of a window (1–30 s, default 5): bytes per calling site from the runtime's allocation ticks (~100 KB each), total bytes exact inside the window; one sampler at a time with `start_cpu_profile` |

How `get_alloc_profile` counts: `total_bytes` is the process's exact allocation (`GC.GetTotalAllocatedBytes`) between the moment the sampling session is established and the moment the window closes. The runtime's rundown at session stop and the parsing of the trace are this tool's own cost: they are not part of `total_bytes` and are reported as `dotnet.tool_overhead_bytes` (tens of MB on the first call, a few MB after). Ticks whose allocation falls inside `DebugAgents.*` code are the sampler's own trace reading and are counted in `dotnet.self_bytes_excluded`; when they exceed half of `total_bytes`, `message` says so at the top level. Ticks whose stack cannot be resolved (no stack attached, or frames missing from the rundown) are counted in `dotnet.ticks_without_stack` and `dotnet.bytes_unattributed`: their bytes stay in `total_bytes` but belong to no site, and `message` says how many. Stack ids are reused by EventPipe within a session, so the parser takes each tick's stack at the moment the event is read (a regression test covers a redefined id); `truncated` keeps its contract meaning (more sites than `limit`).

### Memory Leak Detector (MemoryLeakInspector)

Detect memory leaks via GC heap snapshots and object graph analysis.

| Tool | Description |
|------|-------------|
| `take_heap_snapshot` | Capture a GC heap snapshot for leak analysis |
| `compare_heap_snapshots` | Compare two heap snapshots to identify retained object growth |
| `get_leak_candidates` | Identify objects likely to be memory leaks |

### Deployment/Build Info (DeploymentInspector)

Inspect build metadata, deployment environment, and .NET runtime version.

| Tool | Description |
|------|-------------|
| `get_build_info` | Assembly version, commit hash, and build configuration |
| `get_deployment_info` | Deployment environment, container, and orchestration metadata |
| `get_runtime_version` | .NET runtime version, framework, and feature flags |

### Snapshot & Diff (SnapshotInspector)

Capture and compare runtime state snapshots to track changes over time.

| Tool | Description |
|------|-------------|
| `take_snapshot` | Capture a runtime state snapshot |
| `compare_snapshots` | Compare two snapshots to identify state changes |
| `list_snapshots` | List all saved snapshots with timestamps |

### Network Config Inspector (NetworkConfigInspector)

Answers "what are the effective defaults of the runtime's default outbound HTTP client, and can a
hung downstream hang this process?" plus DNS resolver information. Read-only: nothing opens a
connection, and named/typed clients (`IHttpClientFactory`) are never inspected.

| Tool | Description |
|------|-------------|
| `get_http_client_config` | Defaults of `new HttpClient()` / `SocketsHttpHandler`: connect and overall timeouts, connection pool limits, proxy mode, redirects and TLS minimum version, with warnings for missing timeouts |
| `get_dns_info` | Nameservers, search domains and options from `resolv.conf`, plus a lookup-only resolution of a hostname (default `localhost`) with timing |

`get_http_client_config` reports `null` for the timeouts .NET does not have (no separate TLS
handshake, response-header, read or write timeout): only `HttpClient.Timeout` (100 s) bounds a
call, and `SocketsHttpHandler.ConnectTimeout` is infinite by default, so the tool emits the
matching warnings. `get_dns_info` parses `/etc/resolv.conf` on Linux/macOS (`DEBUG_AGENT_RESOLV_CONF`
points it at another file); on Windows the resolver is configured per network adapter and the
resolver keys are reported as `null`.

## Configuration

```json
{
  "DebugAgent": {
    "Enabled": true,
    "BasePath": "/agent",
    "ApiKey": "",
    "CorsOrigin": "*",
    "MaxSessions": 200,
    "SessionTtlSeconds": 3600,
    "MaxHistoryMessages": 100,
    "MaxBodyBytes": 1048576,
    "RateLimitPerMinute": 60,
    "MetricsIntervalSeconds": 10,
    "RuntimeToggle": false,
    "EnabledFile": "",
    "AllowMutatingTools": false,
    "Llm": {
      "Provider": "openai",
      "Model": "gpt-4o",
      "ApiKey": "",
      "BaseUrl": "https://api.openai.com/v1"
    }
  }
}
```

Every setting can also be set with an environment variable, which always overrides
`appsettings.json`. Use the `DEBUG_AGENT__` prefix (or the plain name where listed):

| Env Var | Default | Description |
|---------|---------|-------------|
| `DEBUG_AGENT__ENABLED` / `DEBUG_AGENT_ENABLED` | `true` | Set `false` to make every `/agent` route answer 404 (read once at start-up) |
| `DEBUG_AGENT__RUNTIME_TOGGLE` / `DEBUG_AGENT_RUNTIME_TOGGLE` | `false` | Opt in to the runtime switch: the agent can then be switched off and on while it runs, through `DEBUG_AGENT_ENABLED_FILE` or `RuntimeSwitch.Enabled`. Without it the switch is inert and nothing changes |
| `DEBUG_AGENT__ENABLED_FILE` / `DEBUG_AGENT_ENABLED_FILE` | *(empty = no file)* | Switch file, polled once a second (needs `DEBUG_AGENT_RUNTIME_TOGGLE=true`): `true`/`false` (also `1`/`0`, `yes`/`no`, `on`/`off`, `enabled`/`disabled`); it also decides the initial state. A missing or unparsable file keeps the last state |
| `DEBUG_AGENT__BASE_PATH` / `DEBUG_AGENT_BASE_PATH` | `/agent` | Mount path |
| `DEBUG_AGENT__API_KEY` / `DEBUG_AGENT_API_KEY` | *(empty = no auth)* | When set, the UI and all `/agent/api/*` require this key |
| `DEBUG_AGENT__CORS_ORIGIN` / `DEBUG_AGENT_CORS_ORIGIN` | `*` | `Access-Control-Allow-Origin`; with an API key set, `*` means same-origin only |
| `DEBUG_AGENT__MAX_SESSIONS` / `DEBUG_AGENT_MAX_SESSIONS` | `200` | In-memory session cap (least-recently-active evicted first); `0` = unlimited |
| `DEBUG_AGENT__SESSION_TTL_SECONDS` / `DEBUG_AGENT_SESSION_TTL_SECONDS` | `3600` | Drop a session's history after this much inactivity; `0` = never |
| `DEBUG_AGENT__MAX_HISTORY` / `DEBUG_AGENT_MAX_HISTORY` | `100` | Stored messages per session (oldest whole rounds dropped); `0` = unlimited |
| `DEBUG_AGENT__MAX_BODY_BYTES` / `DEBUG_AGENT_MAX_BODY_BYTES` | `1048576` | Request body limit for POST endpoints (413 beyond); `0` = unlimited |
| `DEBUG_AGENT__RATE_LIMIT` / `DEBUG_AGENT_RATE_LIMIT` | `60` | `POST /agent/api/chat` requests per client IP per minute (429 beyond); `0` = unlimited |
| `DEBUG_AGENT__TRUSTED_PROXIES` / `DEBUG_AGENT_TRUSTED_PROXIES` | *(empty = loopback & private networks)* | Comma- or semicolon-separated IP addresses or CIDRs of additional trusted reverse proxies for `X-Forwarded-For` client IP resolution (`DebugAgent:TrustedProxies` in `appsettings.json`). When deployed behind a public reverse proxy, you must add its IP/CIDR here — otherwise `X-Forwarded-For` is ignored and all clients are counted as the proxy's address, sharing a single rate-limit budget |
| `DEBUG_AGENT__ALLOW_MUTATING_TOOLS` / `DEBUG_AGENT_ALLOW_MUTATING_TOOLS` | `false` | Opt in to tools with side effects: `trigger_gc`, `set_log_level`, `clear_cache`, and non-GET/HEAD/OPTIONS requests through `test_endpoint` / `batch_test_endpoints` |
| `DEBUG_AGENT__TOOL_TIMEOUT_SECONDS` / `DEBUG_AGENT_TOOL_TIMEOUT_SECONDS` | `30` | Default per-tool timeout in seconds (`DebugAgent:ToolTimeoutSeconds` in `appsettings.json`; values `<= 0` fall back to `30`). Tools that exceed their limit return `{"error": "tool '<name>' timed out after <N> seconds"}` |
| `DEBUG_AGENT__TOOL_RESULT_MAX_CHARS` / `DEBUG_AGENT_TOOL_RESULT_MAX_CHARS` | `12000` | Character budget for one tool result (`DebugAgent:ToolResultMaxChars` in `appsettings.json`). The value must be a plain integer (`+500`, `0500` are 500); unset, empty, padded with spaces, or anything else falls back to `12000`. Integers are clamped to `1000`..`100000` (0 and negatives become `1000`). Results within the budget are sent unchanged; larger ones are trimmed by shape (see below) and always arrive as valid JSON |
| `DEBUG_AGENT__ENDPOINT_ALLOWED_HOSTS` / `DEBUG_AGENT_ENDPOINT_ALLOWED_HOSTS` | *(empty)* | Comma-separated extra hosts `test_endpoint` / `batch_test_endpoints` may target (exact host match, case-insensitive). The final URL is always checked: `http`/`https` only, no `user:password@`, and loopback or a listed host. Redirects are not followed |
| `DEBUG_AGENT__METRICS_INTERVAL_SECONDS` / `DEBUG_AGENT_METRICS_INTERVAL_SECONDS` | `10` | Seconds between flight-recorder samples (`get_metric_trends` / `get_metric_history`); `0` disables sampling and both tools then answer with an error; any other value outside 1..3600 falls back to `10`. The last 720 samples are kept regardless |
| `LLM_BASE_URL` | `https://open.bigmodel.cn/api/coding/paas/v4` | LLM endpoint |
| `LLM_API_KEY` (or `OPENAI_API_KEY`) | (required) | LLM provider key |
| `LLM_MODEL` | `glm-5.2` | Model name |
| `LLM_MAX_TOOL_ROUNDS` | `25` | Max tool-calling rounds |
| `LLM_CONTEXT_WINDOW_TOKENS` | `100000` | Context window size |

### Tool timeouts, parameter caps, and concurrency

- **Registry backstop**: Every tool call runs with a linked `CancellationToken` and a default **30s** deadline (`DEBUG_AGENT_TOOL_TIMEOUT_SECONDS` / `DebugAgent:ToolTimeoutSeconds`). Tools may declare a per-tool limit (e.g., `take_heap_snapshot` = **120s**). In-flight executions are bounded (max **32** concurrent slots) so uncancellable or hung tools cannot exhaust threads or accumulate unbounded tasks.
- **In-tool I/O limits**: `test_endpoint` uses a **5s** connect timeout and **10s** read/total timeout; `batch_test_endpoints` caps at **20** tests and a **25s** total budget; `get_health_status`, `get_db_migrations`, and `get_redis_info` enforce a **10s** timeout; `get_dns_info` and `Microsoft.FeatureManagement` calls enforce a **5s** timeout; `get_handle_limit` (`ulimit`) and `get_tcp_connection_states` (`netstat`) enforce a **2s** subprocess timeout and kill the process tree on expiry. `get_registered_health_checks` inspects `HealthCheckServiceOptions` registrations only and never executes checks.
- **Clamped parameters & cooldowns**: `start_cpu_profile` clamps `duration_seconds` to **1–120s**; `get_alloc_profile` clamps `duration_seconds` to **1–30s** and `limit` to **1–200**; `get_top_functions` clamps `limit` to **1–200**; `get_tcp_connection_states` clamps `limit` to **1–100**; `get_recent_logs`, `search_logs`, and `get_active_requests` clamp `limit` to **1–200**; `get_leak_candidates` clamps `min_snapshots` to **2–20**; `trigger_gc` enforces a **10s** cooldown between calls.
- **Concurrency**: When the model returns multiple tool calls in one turn, contiguous read-only calls run concurrently (max **4** at once) with results returned in original call order; mutating calls run strictly serially.

### Tool result budget

Every tool result (mutating, single read-only, and the concurrent read-only batch alike) is serialized, redacted, and then checked against a character budget of **12000** (`DEBUG_AGENT_TOOL_RESULT_MAX_CHARS` / `DebugAgent:ToolResultMaxChars`). A result within the budget is sent to the model unchanged - a 2 KB list of 60 short items stays complete. Only a result over the budget is trimmed, by shape rather than by a blind cut, and the output is always valid JSON:

- Arrays with more than 50 items keep their first 20 entries and the containing object gets `<field>_truncated: <omitted count>`. If that still does not fit, the round is retried from the original result keeping 10, then 5, then 2 entries.
- String values longer than 2000 characters keep their first 2000 characters followed by `… [truncated, total N chars]`. Keys are never trimmed.
- Objects or arrays nested 7 levels deep or deeper are replaced by `[object, depth limit]`.
- After trimming, a top-level object carries `"truncated": true`; a top-level array becomes `{"items": [...], "items_truncated": N, "truncated": true}`; a top-level string becomes `{"result": "...", "truncated": true}`.
- If nothing fits (for example 4000 short keys), the model receives `{"error": "result too large", "chars": N, "preview": "..."}` instead of half a JSON document.

Tool results are serialized with non-ASCII characters unescaped (a CJK character costs one character of the budget, not six); the request to the LLM and the SSE stream escape again for transport. The tool's own result object is never modified.

### Secret redaction

Every tool result and error message passes through a recursive redactor before reaching the LLM, in addition to source-level masking in configuration, environment, auth, cache, database, Redis, HTTP, log, and health inspectors. Sensitive keys (word-root matching with metadata exemptions such as `password_policy`, `token_count`, `has_secret`, `Authority`, `MaxConnections`) and secret-shaped values (JWTs, PEM private keys, common key prefixes, URI credentials, connection-string passwords/keys, `Bearer`/`Basic` tokens, sensitive headers and query parameters) are always replaced with `[REDACTED]`. Redaction cannot be disabled by tool parameters, configuration, or environment variables.

### Troubleshooting is read-only by default

Only read-only tools are offered to the model. Mutating tools are hidden from the
tool list and refused with a `disabled` error until `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`
(or `"AllowMutatingTools": true` in the `DebugAgent` section of `appsettings.json`).
Endpoint testing still works for `GET`/`HEAD`/`OPTIONS` and only ever targets
the app's own port — `path` must be relative (`/api/...`); the base URL is fixed.
Starting without `DEBUG_AGENT_API_KEY` logs a one-line warning to stderr; it does
not change behaviour.

> **Upgrade note (breaking):** before this change the mutating tools above were
available by default. After upgrading they are hidden from the model and refused
with a `disabled` error; calls with `POST`/`PUT`/`PATCH`/`DELETE` through the
endpoint-testing tools are refused in the same way. Set
`DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true` to restore the previous behaviour.

> **Upgrade note (0.7.2):** `builder.Services.AddDebugAgent()` now reads the LLM
settings from environment variables (`LLM_API_KEY` / `OPENAI_API_KEY`, `LLM_BASE_URL`,
`LLM_MODEL`, or the `DEBUG_AGENT__LLM__*` form). If such variables are present in your
environment they now apply; an `AgentConfig` you pass yourself is never overridden.

### Switching the agent on and off at runtime

`DEBUG_AGENT_ENABLED` is read once, at start-up. To switch a running process, opt in explicitly:

```bash
export DEBUG_AGENT_RUNTIME_TOGGLE=true
export DEBUG_AGENT_ENABLED_FILE=/etc/myapp/debug-agent.enabled   # optional
```

(or `"RuntimeToggle": true` and `"EnabledFile"` in the `DebugAgent` section of `appsettings.json`).
With the opt-in the agent has a process-wide on/off gate with two sources:

- **Switch file** - polled once a second. Content is `true`/`false` (also `1`/`0`,
  `yes`/`no`, `on`/`off`, `enabled`/`disabled`); a missing or unparsable file keeps the
  last state. The file also decides the initial state, so create it with `false` before
  starting to start switched off. In a container, mount it from a ConfigMap or run
  `kubectl exec <pod> -- sh -c 'echo false > /etc/myapp/debug-agent.enabled'`.
- **From the application** - `RuntimeSwitch.Enabled = false` / `RuntimeSwitch.Enabled`
  (namespace `DebugAgents`). `RuntimeSwitch.CanToggle` reports whether the setter has an
  effect, i.e. whether the opt-in is on; the result stays until the file content changes.
  The same two properties are available through dependency injection as `RuntimeSwitchAccessor`.
  Use it to wire the switch to your own admin UI or config centre - authentication is then
  the host's job.

While the agent is switched off every `/agent` route answers 404 - before CORS, auth and
rate limiting, so nothing of the agent is visible - and the flight recorder pauses (its
history is kept for when the agent is switched back on). A request that already passed the
gate, such as a streaming answer, finishes. Sessions, history and the ring buffers are kept.

`DEBUG_AGENT_ENABLED=false` stays a hard-off: nothing is mapped or started and
`RuntimeSwitch.Enabled = true` changes nothing (`CanToggle` is `false`). Without
`DEBUG_AGENT_RUNTIME_TOGGLE` the switch is inert as well (`CanToggle` is `false` and the
setter changes nothing). There is deliberately no HTTP endpoint for the switch: a
switched-off agent must offer nothing to probe.

### Security in production

By default the agent has **no authentication** and allows any origin — fine on a
developer laptop, not on a reachable port. Before exposing it:

```bash
export DEBUG_AGENT_API_KEY=$(openssl rand -hex 32)   # required on every agent route
export DEBUG_AGENT_ENABLED=false                     # or switch it off entirely in prod
```

With a key set, present it as `Authorization: Bearer <key>`, `X-API-Key: <key>`,
or open the UI as `/agent?api_key=<key>` (the page then sends it as a Bearer
header). CORS becomes same-origin only unless `DEBUG_AGENT_CORS_ORIGIN` names an
explicit origin. `POST /api/chat` is rate-limited per client IP: `X-Forwarded-For` is
honoured right-to-left only when the direct peer is loopback, a private network
(`10/8`, `172.16/12`, `192.168/16`, `fc00::/7`, `fe80::/10`, `::1`), or listed in
`DEBUG_AGENT_TRUSTED_PROXIES` (other forwarding headers such as `X-Real-IP` and
`CF-Connecting-IP` are ignored). When deploying behind a public reverse proxy, add
the proxy's IP or CIDR to `DEBUG_AGENT_TRUSTED_PROXIES`, otherwise all clients are
counted as the proxy's IP and share one rate-limit budget.

## Demo Application

The `demo/` directory contains a complete Order Management API that exercises every inspector:

- **EF Core + SQLite** — `OrderDbContext` with entity configuration and auto-seeded data
- **DI Container** — Services registered with all three lifetimes (Singleton, Scoped, Transient)
- **Health Checks** — Custom `DatabaseHealthCheck` + self-check
- **IMemoryCache** — Order caching with TTL and invalidation
- **BackgroundService** — `OrderCleanupService` for stale order cleanup
- **Allocation load** — `AllocationLoadService` (demo only, not part of the DebugAgent library) allocates about 1 MB/s in one method so `get_alloc_profile` has a real site to attribute
- **FluentValidation** — Input validation for order creation
- **HttpClient Factory** — Named client for external API calls
- **Logging** — Structured logging across multiple categories
- **Configuration** — `appsettings.json` with typed `AppSettings` binding

### Run the demo

```bash
cd demo
export OPENAI_API_KEY="sk-..."
dotnet run
```

Then open `http://localhost:5000/agent` and try asking:
- "List all registered services"
- "Show me recent logs"
- "What's the health status?"
- "What endpoints are available?"
- "Show me EF Core DbContext info"
- "What's in the memory cache?"

### Demo API Endpoints

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/orders` | List all orders (cached) |
| GET | `/api/orders/{id}` | Get order by ID |
| POST | `/api/orders` | Create order (validated) |
| POST | `/api/orders/{id}/complete` | Complete an order |
| DELETE | `/api/orders/{id}` | Delete an order |
| GET | `/api/health` | Simple health check |
| GET | `/api/slow` | Slow endpoint (500ms) |
| GET | `/api/error` | Returns 500 error |
| GET | `/api/external-test` | External API call via HttpClient |

## Architecture

```
DebugAgent/
├── AgentContext.cs          # Static IServiceProvider holder
├── Config.cs                # AgentConfig + LLMConfig
├── DebugEngine.cs           # LLM orchestration with tool calling
├── LLMClient.cs             # OpenAI-compatible HTTP client
├── ToolRegistry.cs          # [DebugTool] auto-discovery + schema gen
├── ChatPage.cs              # Embedded chat UI (single HTML page)
├── LogCapture.cs            # In-memory log ring buffer (500 entries)
├── MetricHistory.cs         # Flight recorder: metric sampler, 720-sample ring buffer, hosted service
├── RuntimeSwitch.cs         # Runtime on/off gate: RuntimeSwitch.Enabled / CanToggle, switch-file poller
├── Middleware.cs            # AddDebugAgent() + MapDebugAgent() extensions
└── Inspectors/
    ├── MetricHistoryInspector.cs     # Metric trends and history (get_metric_trends / get_metric_history)
    ├── RuntimeInspector.cs          # Memory, GC, thread pool
    ├── HttpInspector.cs             # HTTP request tracking
    ├── ServiceCollectionInspector.cs # DI container
    ├── ConfigurationInspector.cs    # IConfiguration
    ├── EndpointInspector.cs         # Route endpoints
    ├── HealthCheckInspector.cs      # Health checks
    ├── LoggingInspector.cs          # Log capture and search
    ├── EfCoreInspector.cs           # EF Core DbContext
    ├── CacheInspector.cs            # IMemoryCache
    ├── BackgroundServiceInspector.cs # IHostedService
    ├── SecurityInspector.cs          # Auth, authorization, CORS
    ├── ErrorTrackingInspector.cs     # Error tracking and stats
    ├── LockInspector.cs             # Locks, thread pool, async state
    ├── FeatureFlagInspector.cs      # Feature flags
    ├── EndpointTestingInspector.cs   # Endpoint testing
    ├── MetricsInspector.cs          # System metrics and counters
    ├── FileHandleInspector.cs       # File handle monitoring
    ├── ResourceLimitsInspector.cs   # cgroup limits, TCP socket states
    ├── OutboundHttpInspector.cs     # Outbound HTTP tracking
    ├── RedisInspector.cs            # Redis info and pool stats
    └── WebSocketInspector.cs        # WebSocket connections
```

## How It Works

1. **AddDebugAgent()** captures the DI service collection snapshot and registers `DebugEngine`, `InMemoryLoggerProvider`, `AgentConfig`, the flight-recorder sampler (`MetricSamplerService`, an `IHostedService` that samples from host start and stops on host shutdown) and `RuntimeSwitchAccessor` (the injectable runtime switch; inert unless `DEBUG_AGENT_RUNTIME_TOGGLE=true`)

2. **MapDebugAgent()** initializes `AgentContext` with the `WebApplication` and maps two endpoints:
   - `GET /agent` — Chat UI
   - `POST /agent/api/chat` — SSE streaming chat

3. **ToolRegistry** auto-discovers all `[DebugTool]` methods via reflection at startup

4. **DebugEngine** uses function calling to let the LLM invoke tools, gather data, and explain findings

## Built With

[![ggcode](https://img.shields.io/badge/built%20with-ggcode-blue)](https://github.com/topcheer/ggcode)

This project was built using [ggcode](https://github.com/topcheer/ggcode) — an AI coding assistant for terminal-based development.

## License

MIT
