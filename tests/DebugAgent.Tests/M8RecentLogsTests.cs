using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_log_buffer`, kept under this port's name `get_recent_logs`: the common keys and
// parameters are added, `category` stays in every entry.
[Collection("MutatingFlag")]
public class M8RecentLogsTests : IDisposable
{
    public M8RecentLogsTests() => AgentContext.ResetForTests();
    public void Dispose() => AgentContext.ResetForTests();
    private static readonly string[] Common = { "total", "returned", "entries", "filters" };

    [Fact]
    public void get_recent_logs_without_a_host_returns_every_common_key()
    {
        AgentContext.ResetForTests();
        var result = ContractTool.Call("get_recent_logs");
        ContractTool.AssertKeys(result, Common);
        Assert.Equal(0, result.GetProperty("total").GetInt32());
        Assert.Equal(0, result.GetProperty("returned").GetInt32());
        Assert.Empty(result.GetProperty("entries").EnumerateArray());
        var filters = result.GetProperty("filters");
        Assert.Equal(20, filters.GetProperty("limit").GetInt32());
        Assert.Equal(JsonValueKind.Null, filters.GetProperty("level").ValueKind);
        Assert.Contains("AddDebugAgent", result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task get_recent_logs_defaults_to_20_entries_when_more_are_buffered()
    {
        await using var app = await StartHostAsync();
        try
        {
            var provider = app.Services.GetRequiredService<InMemoryLoggerProvider>();
            var logger = provider.CreateLogger("MyApp.Bulk");
            for (var i = 1; i <= 35; i++)
                logger.LogInformation("entry {Index}", i);

            var res = ContractTool.Call("get_recent_logs");
            Assert.Equal(35, res.GetProperty("total").GetInt32());
            Assert.Equal(20, res.GetProperty("returned").GetInt32());
            Assert.Equal(20, res.GetProperty("filters").GetProperty("limit").GetInt32());
            Assert.Equal(20, res.GetProperty("entries").GetArrayLength());
            Assert.Contains("entry 35", res.GetProperty("entries")[0].GetProperty("message").GetString());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    [Fact]
    public async Task get_recent_logs_filters_by_level_source_text_and_age_newest_first()
    {
        await using var app = await StartHostAsync();
        try
        {
            var provider = app.Services.GetRequiredService<InMemoryLoggerProvider>();
            var logger = provider.CreateLogger("MyApp.Orders.OrderService");
            logger.LogInformation("order {Id} placed", 42);
            logger.LogWarning("slow query on orders");
            logger.LogError(new InvalidOperationException("boom"), "order failed");
            provider.CreateLogger("MyApp.Payments.PaymentService").LogDebug("payment captured");
            provider.AddEntry(new LogEntry(DateTimeOffset.UtcNow.AddMinutes(-5), "MyApp.Orders.OrderService", LogLevel.Error, "old failure"));

            var all = ContractTool.Call("get_recent_logs");
            Assert.Equal(5, all.GetProperty("total").GetInt32());                    // everything in the buffer
            Assert.Equal(5, all.GetProperty("returned").GetInt32());
            var entries = all.GetProperty("entries").EnumerateArray().ToList();
            Assert.Equal("MyApp.Payments.PaymentService", entries[0].GetProperty("source").GetString());   // newest first
            Assert.Equal("MyApp.Payments.PaymentService", entries[0].GetProperty("category").GetString()); // the port's own key stays
            Assert.Matches("^\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}\\.\\d{3}", entries[0].GetProperty("timestamp").GetString());
            Assert.Equal("Debug", entries[0].GetProperty("level").GetString());

            var warnings = ContractTool.Call("get_recent_logs", new() { ["level"] = "warn" });
            Assert.Equal(new[] { "Error", "Warning", "Error" }, warnings.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("level").GetString()).ToArray());
            Assert.Equal("warn", warnings.GetProperty("filters").GetProperty("level").GetString());

            var orders = ContractTool.Call("get_recent_logs", new() { ["source"] = "MyApp.Orders" });
            Assert.Equal(4, orders.GetProperty("returned").GetInt32());
            Assert.All(orders.GetProperty("entries").EnumerateArray(), e => Assert.StartsWith("MyApp.Orders", e.GetProperty("source").GetString()));

            var slow = ContractTool.Call("get_recent_logs", new() { ["contains"] = "SLOW" });
            Assert.Single(slow.GetProperty("entries").EnumerateArray());
            Assert.Equal("slow query on orders", slow.GetProperty("entries")[0].GetProperty("message").GetString());

            var recent = ContractTool.Call("get_recent_logs", new() { ["since_seconds"] = 60 });
            Assert.Equal(4, recent.GetProperty("returned").GetInt32());             // the five-minute-old entry is out

            var failed = ContractTool.Call("get_recent_logs", new() { ["level"] = "error" });
            Assert.Equal("boom", failed.GetProperty("entries")[0].GetProperty("exception").GetString());

            var clamped = ContractTool.Call("get_recent_logs", new() { ["limit"] = 1000 });
            Assert.Equal(200, clamped.GetProperty("filters").GetProperty("limit").GetInt32());
        }
        finally
        {
            await app.StopAsync();
            AgentContext.ResetForTests();
        }
    }

    private static async Task<WebApplication> StartHostAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(TestHostFactory.HardeningConfig());
        var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        return app;
    }
}
