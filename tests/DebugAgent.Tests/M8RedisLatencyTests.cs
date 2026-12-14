using System.Diagnostics;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `get_redis_latency`: PING latency per registered Redis client (IRedisPingClient), with a
// 10 s budget for the measurement and 2 s per PING; nothing registered -> every common key plus a message.
[Collection("MutatingFlag")]
public class M8RedisLatencyTests : IDisposable
{
    public M8RedisLatencyTests() { AgentContext.ResetForTests(); RedisInspector.ResetForTests(); }
    public void Dispose() { RedisInspector.ResetForTests(); AgentContext.ResetForTests(); }

    private sealed class FakeClient(Func<CancellationToken, Task<TimeSpan>> ping) : IRedisPingClient
    {
        public Task<TimeSpan> PingAsync(CancellationToken cancellationToken) => ping(cancellationToken);
    }

    private static IRedisPingClient Delayed(double ms) => new FakeClient(async ct =>
    {
        await Task.Delay(TimeSpan.FromMilliseconds(ms), ct);
        return TimeSpan.FromMilliseconds(ms);
    });

    [Fact]
    public void get_redis_latency_with_nothing_registered_returns_every_common_key()
    {
        var result = ContractTool.Call("get_redis_latency");
        ContractTool.AssertKeys(result, "client_count", "clients", "message");
        Assert.Equal(0, result.GetProperty("client_count").GetInt32());
        Assert.Empty(result.GetProperty("clients").EnumerateArray());
        Assert.Contains("RegisterRedisClient", result.GetProperty("message").GetString());
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "endpoint", "server_version");
    }

    [Fact]
    public void get_redis_latency_measures_every_registered_client()
    {
        RedisInspector.RegisterRedisClient("cache", Delayed(5));
        RedisInspector.RegisterRedisClient("failing", new FakeClient(_ => throw new InvalidOperationException("connection refused")));

        var result = ContractTool.Call("get_redis_latency", new() { ["samples"] = 4 });
        Assert.Equal(2, result.GetProperty("client_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        var clients = result.GetProperty("clients").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);

        var cache = clients["cache"];
        ContractTool.AssertKeys(cache, "name", "samples", "successful_pings", "failed_pings", "min_ms", "avg_ms", "max_ms", "error", "budget_exceeded");
        Assert.Equal(4, cache.GetProperty("samples").GetInt32());
        Assert.Equal(4, cache.GetProperty("successful_pings").GetInt32());
        Assert.Equal(0, cache.GetProperty("failed_pings").GetInt32());
        Assert.True(cache.GetProperty("min_ms").GetDouble() >= 3);
        Assert.True(cache.GetProperty("max_ms").GetDouble() >= cache.GetProperty("avg_ms").GetDouble());
        Assert.Equal(JsonValueKind.Null, cache.GetProperty("error").ValueKind);
        Assert.False(cache.GetProperty("budget_exceeded").GetBoolean());

        var failing = clients["failing"];
        Assert.Equal(0, failing.GetProperty("successful_pings").GetInt32());
        Assert.Equal(4, failing.GetProperty("failed_pings").GetInt32());
        Assert.Equal(JsonValueKind.Null, failing.GetProperty("min_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, failing.GetProperty("avg_ms").ValueKind);
        Assert.Equal("connection refused", failing.GetProperty("error").GetString());
    }

    [Fact]
    public void get_redis_latency_clamps_samples_and_filters_by_client_name()
    {
        var attempts = 0;
        RedisInspector.RegisterRedisClient("a", new FakeClient(_ => { Interlocked.Increment(ref attempts); return Task.FromResult(TimeSpan.Zero); }));
        RedisInspector.RegisterRedisClient("b", Delayed(1));

        var result = ContractTool.Call("get_redis_latency", new() { ["samples"] = 1000, ["client_name"] = "a" });
        Assert.Equal(1, result.GetProperty("client_count").GetInt32());
        Assert.Equal(50, result.GetProperty("clients")[0].GetProperty("samples").GetInt32());
        Assert.Equal(50, attempts);

        var defaults = ContractTool.Call("get_redis_latency", new() { ["samples"] = -7, ["client_name"] = "b" });
        Assert.Equal(10, defaults.GetProperty("clients")[0].GetProperty("samples").GetInt32());
    }

    [Fact]
    public void get_redis_latency_gives_up_on_a_hanging_ping_after_two_seconds()
    {
        var sw = Stopwatch.StartNew();
        RedisInspector.RegisterRedisClient("hung", new FakeClient(async ct => { await Task.Delay(Timeout.Infinite, ct); return TimeSpan.Zero; }));
        var result = ContractTool.Call("get_redis_latency", new() { ["samples"] = 1 });
        sw.Stop();
        var client = result.GetProperty("clients")[0];
        Assert.Equal(0, client.GetProperty("successful_pings").GetInt32());
        Assert.Equal(1, client.GetProperty("failed_pings").GetInt32());
        Assert.Contains("timed out", client.GetProperty("error").GetString());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}
