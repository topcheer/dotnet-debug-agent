using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 step 3 contract `get_alloc_profile`: allocation sites of a window from the runtime's allocation tick
// events over EventPipe, total bytes exact from GC.GetTotalAllocatedBytes; one sampler at a time with the CPU
// profiler; the session always ends with the window, also when the call is cancelled or fails.
[Collection("MutatingFlag")]
public class M8AllocProfileTests
{
    private static readonly string[] Common = { "available", "window_seconds", "since", "total_bytes", "sampled", "sites", "truncated", "message", "error" };

    public M8AllocProfileTests()
    {
        CpuProfileState.ResetForTests();
        AllocProfileState.ResetForTests();
    }

    [Fact]
    public async Task get_alloc_profile_with_nothing_to_allocate_still_answers_every_common_key()
    {
        var sw = Stopwatch.StartNew();
        var result = ContractTool.CallRaw("get_alloc_profile", new() { ["duration_seconds"] = 1 });
        sw.Stop();

        ContractTool.AssertKeys(result, Common);
        ContractTool.AssertKeys(result, "tick_bytes", "dotnet");
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(0.9), $"the window must really be measured (took {sw.Elapsed})");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        Assert.True(result.GetProperty("available").GetBoolean());
        Assert.Equal(1, result.GetProperty("window_seconds").GetInt32());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", result.GetProperty("since").GetString() ?? "");
        Assert.True(result.GetProperty("total_bytes").GetInt64() >= 0);
        Assert.True(result.GetProperty("sampled").GetBoolean());
        Assert.Equal(JsonValueKind.Array, result.GetProperty("sites").ValueKind);
        Assert.Equal(JsonValueKind.False, result.GetProperty("truncated").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
        // Fewer host ticks than ~100 KB allocated: sites is an empty list and the message says why.
        if (result.GetProperty("sites").GetArrayLength() == 0)
            Assert.False(string.IsNullOrEmpty(result.GetProperty("message").GetString()));
        else
            Assert.Equal(JsonValueKind.Null, result.GetProperty("message").ValueKind);
        Assert.Equal(0, EventPipeTraceSession.ActiveSessionCount);
    }

    [Fact]
    public async Task get_alloc_profile_attributes_a_burst_to_its_allocating_method()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var burst = Task.Run(() => M8AllocBurst(stop.Task));
        try
        {
            // Let the burst run before the window opens so ticks are attributed to it.
            await Task.Delay(250);
            var result = ContractTool.CallRaw("get_alloc_profile", new() { ["duration_seconds"] = 2, ["limit"] = 200 });

            Assert.True(result.GetProperty("available").GetBoolean(), result.GetRawText());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
            Assert.True(result.GetProperty("total_bytes").GetInt64() > 1024 * 1024, result.GetProperty("total_bytes").GetInt64().ToString());
            var sites = result.GetProperty("sites").EnumerateArray().ToList();
            Assert.NotEmpty(sites);

            var mine = sites.FirstOrDefault(s => (s.GetProperty("function").GetString() ?? "").Contains("M8AllocSite", StringComparison.Ordinal));
            Assert.True(mine.ValueKind == JsonValueKind.Object, $"no site attributed to M8AllocSite*: {result.GetRawText()}");
            Assert.True(mine.GetProperty("bytes").GetInt64() > 512 * 1024, mine.GetRawText());
            Assert.True(mine.GetProperty("count").GetInt64() >= 1);
            Assert.Equal(JsonValueKind.Null, mine.GetProperty("file").ValueKind);
            Assert.Equal(JsonValueKind.Null, mine.GetProperty("line").ValueKind);

            // Most bytes first.
            var bytes = sites.Select(s => s.GetProperty("bytes").GetInt64()).ToList();
            Assert.Equal(bytes.OrderByDescending(b => b).ToList(), bytes);
            foreach (var s in sites)
                ContractTool.AssertKeys(s, "function", "file", "line", "bytes", "count");

            // The runtime's tick interval, as the ticks of this window report it (about 100 KB).
            var tickBytes = result.GetProperty("tick_bytes").GetInt32();
            Assert.InRange(tickBytes, 16 * 1024, 4 * 1024 * 1024);
            Assert.Equal(JsonValueKind.False, result.GetProperty("truncated").ValueKind);
            Assert.Equal(2, result.GetProperty("window_seconds").GetInt32());
            Assert.Equal(tickBytes, result.GetProperty("dotnet").GetProperty("tick_bytes").GetInt32());
        }
        finally
        {
            stop.SetResult();
            await burst;
        }
    }

    [Fact]
    public async Task get_alloc_profile_honours_limit_and_says_when_sites_were_cut()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var burst = Task.Run(() => M8AllocBurst(stop.Task));
        try
        {
            await Task.Delay(200);
            var all = ContractTool.CallRaw("get_alloc_profile", new() { ["duration_seconds"] = 1, ["limit"] = 200 });
            var siteCount = all.GetProperty("sites").GetArrayLength();
            Assert.True(siteCount >= 2, $"need at least two sites for this check, got {all.GetRawText()}");

            var limited = ContractTool.CallRaw("get_alloc_profile", new() { ["duration_seconds"] = 1, ["limit"] = 1 });
            Assert.Equal(1, limited.GetProperty("sites").GetArrayLength());
            Assert.True(limited.GetProperty("truncated").GetBoolean());

            var clamped = ContractTool.CallRaw("get_alloc_profile", new() { ["duration_seconds"] = 0, ["limit"] = 1000 });
            Assert.Equal(1, clamped.GetProperty("window_seconds").GetInt32());
            Assert.True(clamped.GetProperty("sites").GetArrayLength() <= 200);
        }
        finally
        {
            stop.SetResult();
            await burst;
        }
    }

    [Fact]
    public async Task only_one_sampler_at_a_time_between_cpu_and_allocation()
    {
        // CPU profiling holds the single EventPipe session: get_alloc_profile says who holds it and returns at once.
        var started = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 30 });
        Assert.Equal("started", started.GetProperty("status").GetString());
        try
        {
            var sw = Stopwatch.StartNew();
            var blocked = ContractTool.Call("get_alloc_profile", new() { ["duration_seconds"] = 5 });
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"the blocked call must not wait for a window ({sw.Elapsed})");
            ContractTool.AssertKeys(blocked, Common);
            Assert.False(blocked.GetProperty("available").GetBoolean());
            Assert.Contains("start_cpu_profile", blocked.GetProperty("message").GetString());
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("sites").ValueKind);
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("total_bytes").ValueKind);
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("window_seconds").ValueKind);
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("since").ValueKind);
            Assert.Equal(JsonValueKind.Null, blocked.GetProperty("error").ValueKind);

            // And the other way round: while an allocation window runs, start_cpu_profile answers error.
        }
        finally
        {
            ContractTool.Call("stop_cpu_profile");
        }

        var window = Task.Run(() => AllocProfileInspector.GetAllocProfile(3, 20));
        var deadline = Stopwatch.StartNew();
        while (!AllocProfileState.IsMeasuring && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20);
        Assert.True(AllocProfileState.IsMeasuring);

        var cpu = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 5 });
        Assert.Equal("error", cpu.GetProperty("status").GetString());
        Assert.False(cpu.GetProperty("active").GetBoolean());
        Assert.Contains("get_alloc_profile", cpu.GetProperty("error").GetString());
        Assert.False(CpuProfileState.IsProfiling);

        var second = ContractTool.Call("get_alloc_profile", new() { ["duration_seconds"] = 1 });
        Assert.False(second.GetProperty("available").GetBoolean());
        Assert.Contains("get_alloc_profile", second.GetProperty("message").GetString());

        var first = await window;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(first, ToolResultFormatter.JsonOptions));
        Assert.True(doc.RootElement.GetProperty("available").GetBoolean());
        Assert.False(AllocProfileState.IsMeasuring);

        // With the window over, the CPU profiler gets the session again.
        var again = ContractTool.Call("start_cpu_profile", new() { ["duration_seconds"] = 5 });
        Assert.Equal("started", again.GetProperty("status").GetString());
        ContractTool.Call("stop_cpu_profile");
    }

    [Fact]
    public async Task the_session_always_ends_with_the_window_also_when_cancelled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var sw = Stopwatch.StartNew();
        using (ToolExecutionContext.Push(cts.Token))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AllocProfileInspector.GetAllocProfile(20, 20));
        }
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"cancellation must end the window at once ({sw.Elapsed})");
        Assert.False(AllocProfileState.IsMeasuring);
        Assert.Equal(0, EventPipeTraceSession.ActiveSessionCount);
        Assert.Equal(ProfilerKind.None, ProfilerGate.Current);

        // The next profile runs normally afterwards.
        var next = await AllocProfileInspector.GetAllocProfile(1, 20);
        Assert.Equal(JsonValueKind.True, JsonSerializer.SerializeToElement(next, ToolResultFormatter.JsonOptions).GetProperty("available").ValueKind);
    }

    [Fact]
    public async Task a_failing_parse_releases_the_session_and_reports_error()
    {
        AllocProfileState.StopAndParseOverrideForTests = (_, _) => throw new InvalidOperationException("boom");
        try
        {
            var result = JsonSerializer.SerializeToElement(await AllocProfileInspector.GetAllocProfile(1, 20), ToolResultFormatter.JsonOptions);
            Assert.True(result.GetProperty("available").GetBoolean());
            Assert.Contains("boom", result.GetProperty("error").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("sites").ValueKind);
            Assert.True(result.TryGetProperty("total_bytes", out _));
        }
        finally
        {
            AllocProfileState.StopAndParseOverrideForTests = null;
        }

        Assert.False(AllocProfileState.IsMeasuring);
        Assert.Equal(0, EventPipeTraceSession.ActiveSessionCount);
        Assert.Equal(ProfilerKind.None, ProfilerGate.Current);
    }

    [Fact]
    public async Task get_alloc_profile_without_diagnostics_says_how_to_switch_it_on()
    {
        var previous = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", "0");
            var result = ContractTool.Call("get_alloc_profile", new() { ["duration_seconds"] = 1 });
            ContractTool.AssertKeys(result, Common);
            Assert.False(result.GetProperty("available").GetBoolean());
            Assert.Contains("DOTNET_EnableDiagnostics", result.GetProperty("message").GetString());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("sites").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("total_bytes").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("window_seconds").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
            Assert.Equal(0, EventPipeTraceSession.ActiveSessionCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_EnableDiagnostics", previous);
        }
    }

    // Four distinct allocation sites (one 64 KB array each per round, allocated inside the helper itself so
    // the helper's frame is the leaf of the tick's stack), about 20 MB/s in total: faster, and the runtime's
    // EventPipe buffer overflows and drops ticks.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8AllocBurst(Task until)
    {
        long total = 0;
        var keep = new List<byte[]>();
        while (!until.IsCompleted)
        {
            for (var round = 0; round < 5; round++)
            {
                total += M8AllocSite0(ref keep, total);
                total += M8AllocSite1(ref keep, total);
                total += M8AllocSite2(ref keep, total);
                total += M8AllocSite3(ref keep, total);
            }

            Thread.Sleep(60);
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8AllocSite0(ref List<byte[]> keep, long seed)
    {
        var chunk = new byte[64 * 1024];
        chunk[0] = (byte)seed;
        if (keep.Count < 8) keep.Add(chunk); else keep[(int)(seed % 8)] = chunk;
        return chunk.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8AllocSite1(ref List<byte[]> keep, long seed)
    {
        var chunk = new byte[64 * 1024];
        chunk[1] = (byte)seed;
        if (keep.Count < 8) keep.Add(chunk); else keep[(int)(seed % 8)] = chunk;
        return chunk.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8AllocSite2(ref List<byte[]> keep, long seed)
    {
        var chunk = new byte[64 * 1024];
        chunk[2] = (byte)seed;
        if (keep.Count < 8) keep.Add(chunk); else keep[(int)(seed % 8)] = chunk;
        return chunk.Length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long M8AllocSite3(ref List<byte[]> keep, long seed)
    {
        var chunk = new byte[64 * 1024];
        chunk[3] = (byte)seed;
        if (keep.Count < 8) keep.Add(chunk); else keep[(int)(seed % 8)] = chunk;
        return chunk.Length;
    }
}
