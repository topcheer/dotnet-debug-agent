using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_health_detail`: run one registered health check by name; every common key is present
// whatever happened, with `error` saying why nothing ran.
[Collection("MutatingFlag")]
public class M8HealthDetailTests : IDisposable
{
    public M8HealthDetailTests() => AgentContext.ResetForTests();
    public void Dispose() => AgentContext.ResetForTests();
    [Fact]
    public void get_health_detail_without_a_host_returns_every_common_key()
    {
        AgentContext.ResetForTests();
        var result = ContractTool.Call("get_health_detail", new() { ["component_name"] = "m8-no-such-check" });
        ContractTool.AssertKeys(result, "name", "status", "latency_ms", "details", "available", "error", "timestamp");
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "failure_status", "tags", "exception_type", "description", "registered_checks");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("status").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("latency_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("details").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("available").ValueKind);
        Assert.Equal("Service provider not available", result.GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("timestamp").ValueKind);
    }

    [Fact]
    public async Task get_health_detail_runs_the_named_check_and_maps_its_status()
    {
        await using var app = await StartHostAsync(
            checks => checks
                .AddCheck("api", () => HealthCheckResult.Healthy("fine", new Dictionary<string, object> { ["queue"] = 3, ["password"] = "sentinel-secret" }),
                    tags: new[] { "ready" })
                .AddCheck("degraded", () => HealthCheckResult.Degraded("slow"))
                .AddCheck("throwing", () => throw new InvalidOperationException("connection refused")));
        try
        {
            var api = ContractTool.Call("get_health_detail", new() { ["component_name"] = "api" });
            Assert.Equal("api", api.GetProperty("name").GetString());
            Assert.Equal("UP", api.GetProperty("status").GetString());
            Assert.True(api.GetProperty("latency_ms").GetDouble() >= 0);
            Assert.Equal("fine", api.GetProperty("dotnet").GetProperty("description").GetString());
            Assert.Equal(JsonValueKind.Null, api.GetProperty("error").ValueKind);
            Assert.NotNull(api.GetProperty("timestamp").GetString());
            var details = api.GetProperty("details");
            Assert.Equal(3, details.GetProperty("queue").GetInt32());
            Assert.Equal("[REDACTED]", details.GetProperty("password").GetString());   // M3 redaction on the way out
            var dotnet = api.GetProperty("dotnet");
            Assert.Equal("Unhealthy", dotnet.GetProperty("failure_status").GetString());
            Assert.Equal(new[] { "ready" }, dotnet.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray());
            Assert.Equal("fine", dotnet.GetProperty("description").GetString());
            Assert.Equal(JsonValueKind.Null, dotnet.GetProperty("exception_type").ValueKind);
            Assert.Equal(new[] { "api", "degraded", "throwing" }, dotnet.GetProperty("registered_checks").EnumerateArray().Select(t => t.GetString()).ToArray());

            Assert.Equal("DEGRADED", ContractTool.Call("get_health_detail", new() { ["component_name"] = "degraded" }).GetProperty("status").GetString());

            var throwing = ContractTool.Call("get_health_detail", new() { ["component_name"] = "throwing" });
            Assert.Equal("DOWN", throwing.GetProperty("status").GetString());
            Assert.Equal("connection refused", throwing.GetProperty("error").GetString());
            Assert.Equal("InvalidOperationException", throwing.GetProperty("dotnet").GetProperty("exception_type").GetString());

            var unknown = ContractTool.Call("get_health_detail", new() { ["component_name"] = "m8-no-such-check" });
            Assert.Equal("No health check registered for 'm8-no-such-check'", unknown.GetProperty("error").GetString());
            Assert.Equal(new[] { "api", "degraded", "throwing" }, unknown.GetProperty("available").EnumerateArray().Select(t => t.GetString()).ToArray());
            Assert.Equal(JsonValueKind.Null, unknown.GetProperty("status").ValueKind);
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public async Task get_health_detail_gives_up_after_the_timeout()
    {
        await using var app = await StartHostAsync(checks => checks.AddCheck<HungCheck>("hung"));
        var previous = HealthCheckInspector.HealthCheckTimeout;
        HealthCheckInspector.HealthCheckTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var result = ContractTool.Call("get_health_detail", new() { ["component_name"] = "hung" });
            Assert.Equal(JsonValueKind.Null, result.GetProperty("status").ValueKind);
            Assert.Contains("timed out", result.GetProperty("error").GetString());
        }
        finally
        {
            HealthCheckInspector.HealthCheckTimeout = previous;
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    private sealed class HungCheck : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }

    private static async Task<WebApplication> StartHostAsync(Action<IHealthChecksBuilder> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig());
        configure(builder.Services.AddHealthChecks());
        var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        return app;
    }
}
