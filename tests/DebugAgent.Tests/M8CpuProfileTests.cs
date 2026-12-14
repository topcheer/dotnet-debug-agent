using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

[Collection("ContractTools")]
public class M8CpuProfileTests
{
    private static readonly string[] StartCommonKeys =
        ["status", "active", "duration_seconds", "started_at", "message", "error"];

    private static readonly string[] StopCommonKeys =
        ["status", "elapsed_seconds", "total_samples", "top_functions"];

    private static readonly string[] TopCommonKeys =
        ["count", "sort_by", "functions"];

    [Fact]
    public async Task Start_returns_at_once_samples_a_worker_thread_and_stop_reports_it()
    {
        CpuProfileState.ResetForTests();
        try
        {
            var sw = Stopwatch.StartNew();
            var started = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 3 });
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 1000, $"start_cpu_profile blocked for {sw.ElapsedMilliseconds}ms");
            foreach (var key in StartCommonKeys)
                Assert.True(started.TryGetProperty(key, out _), $"missing start_cpu_profile key {key}");
            Assert.Equal("started", started.GetProperty("status").GetString());
            Assert.True(started.GetProperty("active").GetBoolean());
            Assert.Equal(3, started.GetProperty("duration_seconds").GetInt32());
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", started.GetProperty("started_at").GetString() ?? "");
            Assert.Equal(JsonValueKind.Null, started.GetProperty("error").ValueKind);
            Assert.True(started.TryGetProperty("hint", out _)); // platform key stays

            // Calling start again while running reports already_running with the duration in effect.
            var again = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 9 });
            foreach (var key in StartCommonKeys)
                Assert.True(again.TryGetProperty(key, out _), $"missing already_running key {key}");
            Assert.Equal("already_running", again.GetProperty("status").GetString());
            Assert.True(again.GetProperty("active").GetBoolean());
            Assert.Equal(3, again.GetProperty("duration_seconds").GetInt32());

            // Burn CPU on a different thread (a dedicated worker thread) so we prove the profile
            // covers other threads and does not depend on manual CpuProfileState.RecordMethod calls.
            var burnDone = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() => burnDone.SetResult(M8WorkerCpuBurn(350))) { IsBackground = true };
            worker.Start();
            await burnDone.Task;

            var stopped = ContractTool.Call("stop_cpu_profile");
            foreach (var key in StopCommonKeys)
                Assert.True(stopped.TryGetProperty(key, out _), $"missing stop_cpu_profile key {key}");
            // Existing .NET keys stay (K4).
            foreach (var legacy in new[] { "profile_duration_seconds", "total_methods_profiled", "top_methods", "runtime_counters", "counter_note" })
                Assert.True(stopped.TryGetProperty(legacy, out _), $"missing legacy stop_cpu_profile key {legacy}");

            Assert.Equal("stopped", stopped.GetProperty("status").GetString());
            Assert.True(stopped.GetProperty("elapsed_seconds").GetDouble() > 0);
            Assert.True(stopped.GetProperty("total_samples").GetInt32() > 0, "expected real CPU samples from EventPipe SampleProfiler");

            var fns = stopped.GetProperty("top_functions").EnumerateArray().ToList();
            Assert.NotEmpty(fns);
            foreach (var field in new[] { "function", "file", "line", "self_ms", "total_ms", "samples", "calls" })
                Assert.True(fns[0].TryGetProperty(field, out _), $"missing top_functions[0].{field}");

            // Ask for the top 100 by self time so our worker method is visible (not hidden behind
            // ThreadPool/TestPlatform stack roots) and survives the M6 12,000-char result budget.
            var topAll = ContractTool.Call("get_top_functions", new() { ["limit"] = 100, ["sort_by"] = "self" });
            Assert.Contains(
                topAll.GetProperty("functions").EnumerateArray(),
                f => (f.GetProperty("function").GetString() ?? "").Contains(nameof(M8WorkerCpuBurn), StringComparison.Ordinal));
        }
        finally
        {
            CpuProfileState.ResetForTests();
        }
    }

    [Fact]
    public async Task Stop_without_a_run_returns_not_running_and_after_completion_returns_completed()
    {
        CpuProfileState.ResetForTests();
        try
        {
            var never = ContractTool.Call("stop_cpu_profile");
            foreach (var key in StopCommonKeys)
                Assert.True(never.TryGetProperty(key, out _), $"missing not_running key {key}");
            foreach (var legacy in new[] { "profile_duration_seconds", "total_methods_profiled", "top_methods", "runtime_counters", "counter_note" })
                Assert.True(never.TryGetProperty(legacy, out _), $"missing legacy key {legacy}");
            Assert.Equal("not_running", never.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, never.GetProperty("elapsed_seconds").ValueKind);
            Assert.Equal(JsonValueKind.Null, never.GetProperty("total_samples").ValueKind);
            Assert.Equal(JsonValueKind.Null, never.GetProperty("top_functions").ValueKind);

            // Auto-stop after 1s, then stop_cpu_profile reads the completed run.
            var started = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 1 });
            Assert.Equal("started", started.GetProperty("status").GetString());
            await Task.Run(() => M8WorkerCpuBurn(120));

            // Wait up to 4s for auto-stop to finish.
            var deadline = Stopwatch.StartNew();
            while (CpuProfileState.IsProfiling && deadline.ElapsedMilliseconds < 4000)
                await Task.Delay(50);
            Assert.False(CpuProfileState.IsProfiling);

            var completed = ContractTool.Call("stop_cpu_profile");
            Assert.Equal("completed", completed.GetProperty("status").GetString());
            Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("elapsed_seconds").ValueKind);
            Assert.NotEqual(JsonValueKind.Null, completed.GetProperty("top_functions").ValueKind);
        }
        finally
        {
            CpuProfileState.ResetForTests();
        }
    }

    [Fact]
    public void Get_top_functions_has_common_keys_when_empty_and_sorts_by_contract_and_legacy_names()
    {
        CpuProfileState.ResetForTests();
        try
        {
            var empty = ContractTool.Call("get_top_functions");
            foreach (var key in TopCommonKeys)
                Assert.True(empty.TryGetProperty(key, out _), $"missing empty key {key}");
            foreach (var legacy in new[] { "message", "total_methods", "returned", "currently_profiling" })
                Assert.True(empty.TryGetProperty(legacy, out _), $"missing legacy empty key {legacy}");
            Assert.Equal(0, empty.GetProperty("count").GetInt32());
            Assert.Equal("total", empty.GetProperty("sort_by").GetString());
            Assert.Equal(JsonValueKind.Null, empty.GetProperty("functions").ValueKind);

            // Manually recorded methods still work and feed get_top_functions with both contract and legacy fields.
            CpuProfileState.RecordMethod("OrderService", "FastFrequent", 5.0);
            CpuProfileState.RecordMethod("OrderService", "FastFrequent", 5.0);
            CpuProfileState.RecordMethod("OrderService", "FastFrequent", 5.0);
            CpuProfileState.RecordMethod("OrderService", "SlowRare", 40.0);

            foreach (var (arg, expectedSort, expectedFirst) in new[]
            {
                ("", "total", "OrderService.SlowRare"),
                ("total", "total", "OrderService.SlowRare"),
                ("cumulative", "total", "OrderService.SlowRare"),
                ("self", "self", "OrderService.SlowRare"),
                ("samples", "samples", "OrderService.FastFrequent"),
                ("count", "samples", "OrderService.FastFrequent"),
                ("calls", "calls", "OrderService.FastFrequent"),
            })
            {
                var args = string.IsNullOrEmpty(arg) ? new Dictionary<string, object>() : new Dictionary<string, object> { ["sort_by"] = arg };
                var res = ContractTool.Call("get_top_functions", args);
                foreach (var key in TopCommonKeys)
                    Assert.True(res.TryGetProperty(key, out _), $"missing key {key}");
                Assert.Equal(expectedSort, res.GetProperty("sort_by").GetString());
                Assert.Equal(2, res.GetProperty("count").GetInt32());
                Assert.Equal(2, res.GetProperty("returned").GetInt32());
                Assert.Equal(2, res.GetProperty("total_methods").GetInt32());
                var first = res.GetProperty("functions")[0];
                Assert.Equal(expectedFirst, first.GetProperty("function").GetString());
                Assert.True(first.TryGetProperty("total_ms", out _));
                Assert.True(first.TryGetProperty("self_ms", out _));
                Assert.True(first.TryGetProperty("method_name", out _));
                Assert.True(first.TryGetProperty("cumulative_ms", out _));
            }

            // Limit clamps to 1..200 (contract says 1 to 200).
            var clamped = ContractTool.Call("get_top_functions", new() { ["limit"] = 1 });
            Assert.Equal(1, clamped.GetProperty("count").GetInt32());
            Assert.Equal(1, clamped.GetProperty("returned").GetInt32());
        }
        finally
        {
            CpuProfileState.ResetForTests();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8WorkerCpuBurn(int ms)
    {
        var sw = Stopwatch.StartNew();
        long acc = 1;
        while (sw.ElapsedMilliseconds < ms)
        {
            // Keep the CPU inside this method (not Stopwatch.get_ElapsedTicks) so it gets high self time.
            for (int i = 0; i < 2_000_000; i++)
                acc = unchecked(acc * 1664525L + 1013904223L + i);
        }
        return acc;
    }
}
