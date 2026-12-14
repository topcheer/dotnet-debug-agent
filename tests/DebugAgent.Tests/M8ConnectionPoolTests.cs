using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 contracts `detect_pool_leaks` and `get_pool_wait_stats`. ADO.NET exposes no pool counters, so the
// host registers its pools (optionally with a snapshot) and times acquisitions and checkouts through the
// inspector; with nothing registered both tools say so with every common key.
[Collection("MutatingFlag")]
public class M8ConnectionPoolTests : IDisposable
{
    public M8ConnectionPoolTests() => ConnectionPoolInspector.ResetForTests();
    public void Dispose() => ConnectionPoolInspector.ResetForTests();

    [Fact]
    public void get_pool_wait_stats_with_nothing_registered_returns_every_common_key()
    {
        var result = ContractTool.Call("get_pool_wait_stats");
        ContractTool.AssertKeys(result, "pool_count", "pools", "message");
        Assert.Equal(0, result.GetProperty("pool_count").GetInt32());
        Assert.Empty(result.GetProperty("pools").EnumerateArray());
        Assert.Contains("RegisterPool", result.GetProperty("message").GetString());
    }

    [Fact]
    public void get_pool_wait_stats_reports_timed_acquisitions_with_percentiles()
    {
        ConnectionPoolInspector.RegisterPool("orders", "Npgsql");
        for (var i = 1; i <= 25; i++) ConnectionPoolInspector.RecordAcquire("orders", i);   // 1..25 ms
        ConnectionPoolInspector.RecordAcquire("orders", 0, timedOut: true);

        var result = ContractTool.Call("get_pool_wait_stats");
        Assert.Equal(1, result.GetProperty("pool_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);

        var pool = result.GetProperty("pools")[0];
        ContractTool.AssertKeys(pool, "name", "sample_count", "wait_count", "avg_wait_ms", "min_wait_ms", "max_wait_ms", "p95_wait_ms", "timeout_count", "threads_waiting", "estimated", "message", "provider", "instrumentation");
        Assert.Equal("orders", pool.GetProperty("name").GetString());
        Assert.Equal(25, pool.GetProperty("sample_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("wait_count").ValueKind);   // no driver counter without a snapshot
        Assert.Equal(13.0, pool.GetProperty("avg_wait_ms").GetDouble());
        Assert.Equal(1.0, pool.GetProperty("min_wait_ms").GetDouble());
        Assert.Equal(25.0, pool.GetProperty("max_wait_ms").GetDouble());
        Assert.Equal(24.0, pool.GetProperty("p95_wait_ms").GetDouble());            // nearest-rank over 25 samples
        Assert.Equal(1, pool.GetProperty("timeout_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("threads_waiting").ValueKind);
        Assert.False(pool.GetProperty("estimated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("message").ValueKind);
        Assert.Equal("Npgsql", pool.GetProperty("provider").GetString());
    }

    [Fact]
    public void get_pool_wait_stats_reads_driver_counters_from_a_registered_snapshot()
    {
        ConnectionPoolInspector.RegisterPool("orders", "Npgsql", () => new ConnectionPoolSnapshot(Total: 20, Idle: 2, Active: 18, Waiting: 4, Max: 20, WaitCount: 91, TimeoutCount: 2));
        ConnectionPoolInspector.RegisterPool("other", "SqlClient");

        var result = ContractTool.Call("get_pool_wait_stats");
        var pools = result.GetProperty("pools").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);

        var orders = pools["orders"];
        Assert.Equal(91, orders.GetProperty("wait_count").GetInt32());
        Assert.Equal(2, orders.GetProperty("timeout_count").GetInt32());
        Assert.Equal(4, orders.GetProperty("threads_waiting").GetInt32());
        Assert.Equal(0, orders.GetProperty("sample_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, orders.GetProperty("avg_wait_ms").ValueKind);
        Assert.Contains("RecordAcquire", orders.GetProperty("message").GetString());

        Assert.Equal(JsonValueKind.Null, pools["other"].GetProperty("wait_count").ValueKind);

        var only = ContractTool.Call("get_pool_wait_stats", new() { ["pool_name"] = "other" });
        Assert.Equal(1, only.GetProperty("pool_count").GetInt32());
        Assert.Equal("other", only.GetProperty("pools")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void detect_pool_leaks_with_nothing_registered_returns_every_common_key()
    {
        var result = ContractTool.Call("detect_pool_leaks");
        ContractTool.AssertKeys(result, "leak_detected", "threshold_seconds", "pools", "message");
        Assert.False(result.GetProperty("leak_detected").GetBoolean());
        Assert.Equal(30, result.GetProperty("threshold_seconds").GetInt32());
        Assert.Empty(result.GetProperty("pools").EnumerateArray());
        Assert.Contains("RegisterPool", result.GetProperty("message").GetString());
    }

    [Fact]
    public void detect_pool_leaks_flags_connections_held_longer_than_the_threshold()
    {
        ConnectionPoolInspector.RegisterPool("orders", "Npgsql");
        ConnectionPoolInspector.RecordCheckout("orders", "conn-1");
        ConnectionPoolInspector.RecordCheckout("orders", "conn-2");
        ConnectionPoolInspector.RecordReturn("orders", "conn-2");

        var result = ContractTool.Call("detect_pool_leaks", new() { ["threshold_seconds"] = 0 });
        Assert.True(result.GetProperty("leak_detected").GetBoolean());
        Assert.Equal(0, result.GetProperty("threshold_seconds").GetInt32());
        var pool = result.GetProperty("pools")[0];
        Assert.True(pool.GetProperty("leak_detected").GetBoolean());
        Assert.Equal("high", pool.GetProperty("risk_level").GetString());
        var held = pool.GetProperty("long_held_connections").EnumerateArray().ToList();
        Assert.Single(held);
        Assert.True(held[0].GetProperty("held_seconds").GetDouble() >= 0);
        Assert.Contains(pool.GetProperty("issues").EnumerateArray(), i => i.GetProperty("type").GetString() == "long_held");
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("stats").ValueKind);

        // Released connections are not held any more.
        ConnectionPoolInspector.RecordReturn("orders", "conn-1");
        var after = ContractTool.Call("detect_pool_leaks", new() { ["threshold_seconds"] = 0 });
        Assert.False(after.GetProperty("leak_detected").GetBoolean());
        Assert.Empty(after.GetProperty("pools")[0].GetProperty("long_held_connections").EnumerateArray());
    }

    [Fact]
    public void detect_pool_leaks_reads_an_exhausted_pool_from_its_snapshot()
    {
        ConnectionPoolInspector.RegisterPool("orders", "Npgsql", () => new ConnectionPoolSnapshot(Total: 20, Idle: 0, Active: 20, Waiting: 6, Max: 20));
        var result = ContractTool.Call("detect_pool_leaks");
        var pool = result.GetProperty("pools")[0];
        Assert.True(result.GetProperty("leak_detected").GetBoolean());
        Assert.Equal("high", pool.GetProperty("risk_level").GetString());
        var types = pool.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("type").GetString()).ToList();
        Assert.Contains("pool_exhausted", types);
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("long_held_connections").ValueKind); // no checkout recorded
        var stats = pool.GetProperty("stats");
        Assert.Equal(20, stats.GetProperty("active").GetInt32());
        Assert.Equal(6, stats.GetProperty("waiting").GetInt32());
    }
}
