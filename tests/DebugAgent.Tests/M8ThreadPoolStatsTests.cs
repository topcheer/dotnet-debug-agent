using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 step 3 platform tool `get_threadpool_stats`: thread-pool state in constant time and read-only.
[Collection("MutatingFlag")]
public class M8ThreadPoolStatsTests
{
    private static readonly string[] Keys = { "worker_threads", "io_threads", "thread_count", "pending_work_items", "completed_work_items", "queue_depth", "since", "message", "dotnet" };

    [Fact]
    public void get_threadpool_stats_reports_worker_and_io_threads_with_busy_and_available()
    {
        var result = ContractTool.CallRaw("get_threadpool_stats");
        ContractTool.AssertKeys(result, Keys);

        foreach (var group in new[] { "worker_threads", "io_threads" })
        {
            var threads = result.GetProperty(group);
            ContractTool.AssertKeys(threads, "max", "min", "available", "busy");
            var max = threads.GetProperty("max").GetInt32();
            var min = threads.GetProperty("min").GetInt32();
            var available = threads.GetProperty("available").GetInt32();
            var busy = threads.GetProperty("busy").GetInt32();
            Assert.True(max > 0);
            Assert.True(min > 0 && min <= max);
            Assert.InRange(available, 0, max);
            Assert.Equal(max - available, busy);
        }

        Assert.True(result.GetProperty("thread_count").GetInt32() > 0);
        Assert.True(result.GetProperty("pending_work_items").GetInt64() >= 0);
        Assert.True(result.GetProperty("completed_work_items").GetInt64() >= 0);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", result.GetProperty("since").GetString() ?? "");
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "worker_tracking_enabled", "completed_items_since", "note");
    }

    // Under load the tool body is called directly: going through the registry would block the test thread on
    // the registry's async Task, whose completion is marshalled through the very thread pool the queued items
    // are starving (the registry's own behaviour for every synchronous tool, not this tool's).
    private static JsonElement Stats() =>
        JsonSerializer.SerializeToElement(ThreadPoolInspector.GetThreadPoolStats(), ToolResultFormatter.JsonOptions);

    [Fact]
    public async Task get_threadpool_stats_sees_queued_work_items_and_lets_the_queue_drain()
    {
        // 400 blocked items: the pool injects workers slowly, so most of them stay queued for a while.
        var before = Stats();
        var completedBefore = before.GetProperty("completed_work_items").GetInt64();

        var gate = new ManualResetEventSlim(false);
        var blocked = new List<Task>();
        for (var i = 0; i < 400; i++)
            blocked.Add(Task.Run(() => gate.Wait()));
        await Task.Delay(250);

        var queued = Stats();
        var pending = queued.GetProperty("pending_work_items").GetInt64();
        Assert.True(pending > 0, $"queued work items must show in pending_work_items: {queued.GetRawText()}");
        Assert.Equal(pending, queued.GetProperty("queue_depth").GetInt64());
        Assert.True(queued.GetProperty("worker_threads").GetProperty("busy").GetInt32() > 0);

        gate.Set();
        await Task.WhenAll(blocked);
        await Task.Delay(200);

        var after = Stats();
        Assert.True(after.GetProperty("completed_work_items").GetInt64() > completedBefore);
        Assert.True(after.GetProperty("pending_work_items").GetInt64() < pending);
    }

    [Fact]
    public void get_threadpool_stats_is_read_only_offered_and_changes_nothing()
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(DebugEngine).Assembly);
        var tool = registry.Get("get_threadpool_stats");
        Assert.NotNull(tool);
        Assert.False(tool.Mutating);
        Assert.Contains("get_threadpool_stats", registry.OfferedNames());
        var schema = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
            .Single(s => s.GetProperty("function").GetProperty("name").GetString() == "get_threadpool_stats");
        Assert.Empty(schema.GetProperty("function").GetProperty("parameters").GetProperty("properties").EnumerateObject());

        ThreadPool.GetMinThreads(out var minBefore, out var minIoBefore);
        ThreadPool.GetMaxThreads(out var maxBefore, out var maxIoBefore);
        ContractTool.CallRaw("get_threadpool_stats");
        ThreadPool.GetMinThreads(out var minAfter, out var minIoAfter);
        ThreadPool.GetMaxThreads(out var maxAfter, out var maxIoAfter);
        Assert.Equal((minBefore, minIoBefore, maxBefore, maxIoBefore), (minAfter, minIoAfter, maxAfter, maxIoAfter));
    }
}
