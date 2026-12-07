# .NET Debug Agent

An AI-powered runtime debugging agent that embeds directly into your ASP.NET Core application. Add one package reference, configure an LLM key, and chat with your live app at `/agent` to inspect DI services, configuration, health checks, logs, EF Core, cache, endpoints, memory, GC, and much more.

[![NuGet](https://img.shields.io/nuget/v/DebugAgent.svg)](https://www.nuget.org/packages/DebugAgent/)
![Tools](https://img.shields.io/badge/tools-78-blue)
![Inspectors](https://img.shields.io/badge/inspectors-26-green)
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
5. Document the configuration without values: LLM_API_KEY (or DEBUG_AGENT__LLM__API_KEY, DEBUG_AGENT__LLM__BASE_URL, DEBUG_AGENT__LLM__MODEL) and DEBUG_AGENT_API_KEY for reachable environments. If the project already sets DEBUG_AGENT__LLM__ keys in appsettings, keep them and only add what is missing.
Constraints:
- Configuration comes from environment variables only. Never hard-code keys and never commit secrets.
- Do not change application behaviour, existing routes or middleware order beyond mounting the agent.
- The agent has no authentication by default; that is only acceptable on localhost. Document DEBUG_AGENT_API_KEY (required on the UI and every /agent/api/* route) and DEBUG_AGENT_ENABLED=false for any reachable environment and do not weaken either.
- Leave DEBUG_AGENT_ALLOW_MUTATING_TOOLS off: troubleshooting stays read-only unless I opt in.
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
<PackageReference Include="DebugAgent" Version="0.7.2" />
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

## Inspectors & Tools (78 tools across 26 inspectors)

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
| `get_configuration_keys` | List all config keys and values (secrets automatically masked) |
| `get_configuration_value` | Get a specific key's value and which provider it comes from |

### HTTP Endpoints (EndpointInspector)

Inspect ASP.NET Core endpoint routing — all registered routes from controllers and minimal APIs.

| Tool | Description |
|------|-------------|
| `get_endpoints` | List all registered HTTP endpoints (path, method, display name) |
| `get_endpoint_detail` | Get metadata for endpoints matching a path pattern |

### Health Checks (HealthCheckInspector)

Run and inspect `Microsoft.Extensions.Diagnostics.HealthChecks`.

| Tool | Description |
|------|-------------|
| `get_health_status` | Run all health checks and return per-component status with timing |
| `get_registered_health_checks` | List all registered health checks without executing them |

### Logging (LoggingInspector)

Query recent application logs captured by the built-in in-memory ring buffer (500 entries).

| Tool | Description |
|------|-------------|
| `get_recent_logs` | Get recent log entries (filter by level, configurable limit) |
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
| `get_db_connection_stats` | Get connection state, provider, and database info |

### Memory Cache (CacheInspector)

Inspect `IMemoryCache` contents via reflection.

| Tool | Description |
|------|-------------|
| `get_cache_keys` | List all keys in the in-memory cache |
| `get_cache_stats` | Get cache entry count and internal statistics |
| `get_cache_value` | Get the value of a specific cache key |
| `clear_cache` | Remove every entry from the application's `IMemoryCache` *(mutating: hidden unless `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`)* |

### Background Services (BackgroundServiceInspector)

Inspect `IHostedService` / `BackgroundService` implementations.

| Tool | Description |
|------|-------------|
| `get_hosted_services` | List all registered hosted services |
| `get_background_service_detail` | Get fields, properties, and inheritance chain for a service |

### .NET Runtime (RuntimeInspector)

Inspect CLR runtime: memory, GC, thread pool, and process info.

| Tool | Description |
|------|-------------|
| `get_thread_pool_info` | Thread pool worker and IO threads, queue length |
| `get_process_info` | Process ID, uptime, CPU, thread count |
| `trigger_gc` | Trigger garbage collection and show before/after comparison *(mutating: hidden unless `DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true`)* |
| `get_disk_usage` | Get disk usage for current working directory |
| `get_environment_variables` | List environment variables (potential secrets masked) |
| `get_memory_stats` | Get .NET memory statistics: GC, working set, managed heap |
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

### Error Tracking (ErrorTrackingInspector)

Track and analyze recent application errors and exception statistics.

| Tool | Description |
|------|-------------|
| `get_recent_errors` | Get recent unhandled exceptions and error-level events |
| `get_error_stats` | Aggregate error statistics (count by type, frequency, trends) |

### Locks & Concurrency (LockInspector)

Diagnose thread pool starvation, lock contention, and async state issues.

| Tool | Description |
|------|-------------|
| `get_thread_pool_starvation` | Detect thread pool starvation indicators and queue depth |
| `get_lock_contention` | Get lock contention statistics and contention rate |
| `get_async_state` | Inspect async state machine details and pending continuations |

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
| `start_cpu_profile` | Start a CPU profiling session (EventPipe/dotnet-trace) |
| `stop_cpu_profile` | Stop CPU profiling and return collected profile data |
| `get_top_functions` | Get top CPU-consuming methods from the current profile |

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
| `DEBUG_AGENT__ENABLED` / `DEBUG_AGENT_ENABLED` | `true` | Set `false` to make every `/agent` route answer 404 |
| `DEBUG_AGENT__BASE_PATH` / `DEBUG_AGENT_BASE_PATH` | `/agent` | Mount path |
| `DEBUG_AGENT__API_KEY` / `DEBUG_AGENT_API_KEY` | *(empty = no auth)* | When set, the UI and all `/agent/api/*` require this key |
| `DEBUG_AGENT__CORS_ORIGIN` / `DEBUG_AGENT_CORS_ORIGIN` | `*` | `Access-Control-Allow-Origin`; with an API key set, `*` means same-origin only |
| `DEBUG_AGENT__MAX_SESSIONS` / `DEBUG_AGENT_MAX_SESSIONS` | `200` | In-memory session cap (least-recently-active evicted first); `0` = unlimited |
| `DEBUG_AGENT__SESSION_TTL_SECONDS` / `DEBUG_AGENT_SESSION_TTL_SECONDS` | `3600` | Drop a session's history after this much inactivity; `0` = never |
| `DEBUG_AGENT__MAX_HISTORY` / `DEBUG_AGENT_MAX_HISTORY` | `100` | Stored messages per session (oldest whole rounds dropped); `0` = unlimited |
| `DEBUG_AGENT__MAX_BODY_BYTES` / `DEBUG_AGENT_MAX_BODY_BYTES` | `1048576` | Request body limit for POST endpoints (413 beyond); `0` = unlimited |
| `DEBUG_AGENT__RATE_LIMIT` / `DEBUG_AGENT_RATE_LIMIT` | `60` | `POST /agent/api/chat` requests per client IP per minute (429 beyond); `0` = unlimited |
| `DEBUG_AGENT__ALLOW_MUTATING_TOOLS` / `DEBUG_AGENT_ALLOW_MUTATING_TOOLS` | `false` | Opt in to tools with side effects: `trigger_gc`, `set_log_level`, `clear_cache`, and non-GET/HEAD/OPTIONS requests through `test_endpoint` / `batch_test_endpoints` |
| `LLM_BASE_URL` | `https://open.bigmodel.cn/api/coding/paas/v4` | LLM endpoint |
| `LLM_API_KEY` (or `OPENAI_API_KEY`) | (required) | LLM provider key |
| `LLM_MODEL` | `glm-5.2` | Model name |
| `LLM_MAX_TOOL_ROUNDS` | `25` | Max tool-calling rounds |
| `LLM_CONTEXT_WINDOW_TOKENS` | `100000` | Context window size |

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
explicit origin. `POST /api/chat` is rate-limited per client IP (first
`X-Forwarded-For` hop when behind a proxy — only trust it behind one you control).

## Demo Application

The `demo/` directory contains a complete Order Management API that exercises every inspector:

- **EF Core + SQLite** — `OrderDbContext` with entity configuration and auto-seeded data
- **DI Container** — Services registered with all three lifetimes (Singleton, Scoped, Transient)
- **Health Checks** — Custom `DatabaseHealthCheck` + self-check
- **IMemoryCache** — Order caching with TTL and invalidation
- **BackgroundService** — `OrderCleanupService` for stale order cleanup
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
├── Middleware.cs            # AddDebugAgent() + MapDebugAgent() extensions
└── Inspectors/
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

1. **AddDebugAgent()** captures the DI service collection snapshot and registers `DebugEngine`, `InMemoryLoggerProvider`, and `AgentConfig`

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
