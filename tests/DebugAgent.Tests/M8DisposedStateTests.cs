using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for the disposed-registration / disposed-IServiceProvider contract:
// when a host's service provider or a registered callback/store/client has already been
// disposed (e.g. during shutdown or after replacement), every M8 registration-backed tool
// must still answer with all common keys and a plain unavailability message — never throw
// an unhandled ObjectDisposedException or surface a bare {"error":"Cannot access a disposed object..."}.
[Collection("MutatingFlag")]
public class M8DisposedStateTests : IDisposable
{
    public M8DisposedStateTests() => ResetAll();
    public void Dispose() => ResetAll();

    private static void ResetAll()
    {
        AgentContext.ResetForTests();
        BackgroundServiceInspector.ResetForTests();
        SessionInspector.ResetForTests();
        RedisInspector.ResetForTests();
        ConnectionPoolInspector.ResetForTests();
    }

    private static async Task MapAndDisposeHostAsync(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig());
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.MapDebugAgent();
        var disposedProvider = app.Services;
        await app.StartAsync();
        await app.StopAsync();
        await app.DisposeAsync();
        // ApplicationStopped already cleared AgentContext; explicitly pin the disposed provider
        // back to simulate a call racing with shutdown before the callback runs (or a provider
        // disposed independently).
        AgentContext.SetServicesForTests(disposedProvider);
    }

    [Fact]
    public async Task AgentContext_clears_itself_when_mapped_host_stops()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig());
        await using var app = builder.Build();
        app.MapDebugAgent();
        Assert.NotNull(AgentContext.Services);
        await app.StartAsync();
        await app.StopAsync();
        Assert.Null(AgentContext.Services);
    }

    [Fact]
    public async Task get_job_history_after_host_disposed_returns_common_keys_without_error()
    {
        await MapAndDisposeHostAsync();

        var result = ContractTool.Call("get_job_history");
        ContractTool.AssertKeys(result, "job_count", "jobs", "available", "message");
        Assert.Equal(0, result.GetProperty("job_count").GetInt32());
        Assert.Empty(result.GetProperty("jobs").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("message").GetString()));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("dotnet").GetProperty("state").ValueKind);

        // Even with a job recorded, a disposed host service provider must not break the answer.
        BackgroundServiceInspector.RecordJobExecution("nightly", TimeSpan.FromMilliseconds(25), true);
        var withJob = ContractTool.Call("get_job_history");
        Assert.Equal(1, withJob.GetProperty("job_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, withJob.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, withJob.GetProperty("jobs")[0].GetProperty("state").ValueKind);
    }

    [Fact]
    public async Task get_active_sessions_after_store_or_host_disposed_returns_common_keys_with_unavailable_note()
    {
        await MapAndDisposeHostAsync(services =>
        {
            services.AddDistributedMemoryCache();
            services.AddSession();
        });
        SessionInspector.RegisterSessionStore("disposed-store", new DisposedSessionStore());

        var result = ContractTool.Call("get_active_sessions");
        ContractTool.AssertKeys(result, "total_sessions", "stores", "message");
        Assert.Equal(0, result.GetProperty("total_sessions").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("dotnet").GetProperty("session_options").ValueKind);

        var store = Assert.Single(result.GetProperty("stores").EnumerateArray());
        Assert.Equal("disposed-store", store.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, store.GetProperty("active_count").ValueKind);
        Assert.Equal(JsonValueKind.Null, store.GetProperty("sessions").ValueKind);
        Assert.Equal(JsonValueKind.Null, store.GetProperty("error").ValueKind);
        Assert.Contains("disposed", store.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unavailable", result.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task get_redis_latency_after_client_or_host_disposed_returns_common_keys_with_unavailable_note()
    {
        await MapAndDisposeHostAsync();
        RedisInspector.RegisterRedisClient("disposed-redis", new DisposedRedisClient());

        var result = ContractTool.Call("get_redis_latency", new() { ["samples"] = 3 });
        ContractTool.AssertKeys(result, "client_count", "clients", "message");
        Assert.Equal(1, result.GetProperty("client_count").GetInt32());

        var client = Assert.Single(result.GetProperty("clients").EnumerateArray());
        Assert.Equal("disposed-redis", client.GetProperty("name").GetString());
        Assert.Equal(0, client.GetProperty("successful_pings").GetInt32());
        Assert.Equal(JsonValueKind.Null, client.GetProperty("min_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, client.GetProperty("avg_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, client.GetProperty("max_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, client.GetProperty("error").ValueKind);
        Assert.Contains("disposed", client.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unavailable", result.GetProperty("message").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void detect_pool_leaks_and_get_pool_wait_stats_after_snapshot_target_disposed_return_common_keys_with_unavailable_note()
    {
        ConnectionPoolInspector.RegisterPool("disposed-pool", "Npgsql", () => throw new ObjectDisposedException("NpgsqlDataSource"));

        var wait = ContractTool.Call("get_pool_wait_stats");
        ContractTool.AssertKeys(wait, "pool_count", "pools", "message");
        Assert.Equal(1, wait.GetProperty("pool_count").GetInt32());
        var waitPool = Assert.Single(wait.GetProperty("pools").EnumerateArray());
        Assert.Equal("disposed-pool", waitPool.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, waitPool.GetProperty("wait_count").ValueKind);
        Assert.Contains("disposed", waitPool.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

        var leaks = ContractTool.Call("detect_pool_leaks");
        ContractTool.AssertKeys(leaks, "leak_detected", "threshold_seconds", "pools", "message");
        Assert.False(leaks.GetProperty("leak_detected").GetBoolean());
        var leakPool = Assert.Single(leaks.GetProperty("pools").EnumerateArray());
        Assert.Equal("disposed-pool", leakPool.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, leakPool.GetProperty("stats").ValueKind);
        Assert.Contains("disposed", leakPool.GetProperty("note").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task get_health_detail_after_host_disposed_returns_common_keys_with_unavailable_note()
    {
        await MapAndDisposeHostAsync(services =>
            services.AddHealthChecks().AddCheck("db", () => HealthCheckResult.Healthy("ok")));

        var result = ContractTool.Call("get_health_detail", new() { ["component_name"] = "db" });
        ContractTool.AssertKeys(result, "name", "status", "latency_ms", "details", "available", "error", "timestamp");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("status").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("latency_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("details").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("timestamp").ValueKind);
        // Unavailable message rather than an unhandled ObjectDisposedException text.
        Assert.DoesNotContain("Cannot access a disposed object", result.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unavailable", result.GetProperty("message").GetString() ?? result.GetProperty("error").GetString() ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task get_cors_config_and_get_recent_logs_after_host_disposed_return_common_keys()
    {
        await MapAndDisposeHostAsync(services =>
            services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin())));

        var cors = ContractTool.Call("get_cors_config");
        ContractTool.AssertKeys(cors, "detected", "source", "origins", "allow_all_origins", "methods", "headers", "expose_headers", "allow_credentials", "max_age", "message");
        Assert.False(cors.GetProperty("detected").GetBoolean());
        Assert.DoesNotContain("Cannot access a disposed object", cors.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var logs = ContractTool.Call("get_recent_logs");
        ContractTool.AssertKeys(logs, "total", "returned", "entries", "filters");
        Assert.Equal(0, logs.GetProperty("total").GetInt32());
        Assert.Empty(logs.GetProperty("entries").EnumerateArray());
        Assert.DoesNotContain("Cannot access a disposed object", logs.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DisposedSessionStore : ISessionStoreInspector
    {
        public IReadOnlyList<ActiveSession>? ListSessions() => throw new ObjectDisposedException("SessionStore");
        public int? CountSessions() => throw new ObjectDisposedException("SessionStore");
    }

    private sealed class DisposedRedisClient : IRedisPingClient
    {
        public Task<TimeSpan> PingAsync(CancellationToken cancellationToken) =>
            throw new ObjectDisposedException("ConnectionMultiplexer");
    }
}
