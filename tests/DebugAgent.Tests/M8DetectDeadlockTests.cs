using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 contract `detect_deadlock`. .NET cannot walk another thread's stack in-process, so the wait graph
// is built from the locks the host registered and the waits and ownership it recorded; with nothing
// registered the tool says so instead of inventing a number.
[Collection("MutatingFlag")]
public class M8DetectDeadlockTests : IDisposable
{
    private static readonly string[] Common = { "deadlock_detected", "detection", "blocked_thread_count", "deadlocked_threads", "waiting_threads", "cycle_count", "risk_level", "recommendation" };

    public M8DetectDeadlockTests() => LockInspector.ResetForTests();
    public void Dispose() => LockInspector.ResetForTests();

    [Fact]
    public void detect_deadlock_with_nothing_registered_answers_unavailable_with_every_common_key()
    {
        var result = ContractTool.Call("detect_deadlock");
        ContractTool.AssertKeys(result, Common);
        ContractTool.AssertKeys(result.GetProperty("dotnet"), "contentions_per_minute", "thread_pool", "async", "registered_locks", "note");

        Assert.Equal(JsonValueKind.Null, result.GetProperty("deadlock_detected").ValueKind);
        Assert.Equal("unavailable", result.GetProperty("detection").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("blocked_thread_count").ValueKind);
        Assert.Empty(result.GetProperty("deadlocked_threads").EnumerateArray());
        Assert.Empty(result.GetProperty("waiting_threads").EnumerateArray());
        Assert.Equal(0, result.GetProperty("cycle_count").GetInt32());
        Assert.Equal("none", result.GetProperty("risk_level").GetString());
        Assert.Contains("RegisterLock", result.GetProperty("recommendation").GetString());
        Assert.Empty(result.GetProperty("dotnet").GetProperty("registered_locks").EnumerateArray());
    }

    [Fact]
    public async Task detect_deadlock_finds_a_cycle_built_from_registered_locks()
    {
        LockInspector.RegisterLock("A", new object());
        LockInspector.RegisterLock("B", new object());

        using var bothAcquired = new ManualResetEventSlim();
        using var bothWaiting = new ManualResetEventSlim();
        using var letGo = new ManualResetEventSlim();
        var worker1 = Task.Run(() =>
        {
            LockInspector.RecordAcquire("A", "worker-1");
            bothAcquired.Wait();
            LockInspector.RecordWaitStart("B", "worker-1");
            bothWaiting.Set();
            letGo.Wait();
            LockInspector.RecordWaitEnd("B");
            LockInspector.RecordRelease("A");
        });
        var worker2 = Task.Run(() =>
        {
            LockInspector.RecordAcquire("B", "worker-2");
            bothAcquired.Set();
            LockInspector.RecordWaitStart("A", "worker-2");
            bothWaiting.Wait();
            letGo.Wait();
            LockInspector.RecordWaitEnd("A");
            LockInspector.RecordRelease("B");
        });
        bothWaiting.Wait(TimeSpan.FromSeconds(10));

        var result = ContractTool.Call("detect_deadlock");
        letGo.Set();
        await Task.WhenAll(worker1, worker2).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.GetProperty("deadlock_detected").GetBoolean());
        Assert.Equal("heuristic", result.GetProperty("detection").GetString());
        Assert.Equal(1, result.GetProperty("cycle_count").GetInt32());
        Assert.Equal(2, result.GetProperty("blocked_thread_count").GetInt32());
        Assert.Equal("high", result.GetProperty("risk_level").GetString());

        var deadlocked = result.GetProperty("deadlocked_threads").EnumerateArray().ToList();
        Assert.Equal(2, deadlocked.Count);
        var first = deadlocked.Single(t => t.GetProperty("name").GetString() == "worker-1");
        Assert.Equal("B", first.GetProperty("waiting_on_lock").GetString());
        Assert.Equal("worker-2", first.GetProperty("lock_owner").GetString());
        Assert.Equal(JsonValueKind.String, first.GetProperty("state").ValueKind);

        var waiting = result.GetProperty("waiting_threads").EnumerateArray().ToList();
        Assert.Equal(2, waiting.Count);
        Assert.All(waiting, w => Assert.True(w.GetProperty("wait_ms").GetDouble() >= 0));
        Assert.Contains("lock ordering", result.GetProperty("recommendation").GetString());

        // Once both threads let go the graph is empty again.
        var after = ContractTool.Call("detect_deadlock");
        Assert.False(after.GetProperty("deadlock_detected").GetBoolean());
        Assert.Equal(0, after.GetProperty("cycle_count").GetInt32());
        Assert.Empty(after.GetProperty("waiting_threads").EnumerateArray());
        Assert.Equal("none", after.GetProperty("risk_level").GetString());
    }

    [Fact]
    public void detect_deadlock_ignores_waits_on_locks_that_are_not_registered()
    {
        LockInspector.RecordWaitStart("not-registered", "worker-x");
        LockInspector.RecordAcquire("also-not-registered", "worker-y");
        var result = ContractTool.Call("detect_deadlock");
        Assert.Equal("unavailable", result.GetProperty("detection").GetString());
        Assert.Empty(result.GetProperty("waiting_threads").EnumerateArray());
    }
}
