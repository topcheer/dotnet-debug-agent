using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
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
        await Task.CompletedTask; // keeps the signature the other allocation tests share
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
        // total_bytes is the host's (and the sampler's) allocation inside the window only: the rundown the runtime
        // emits when the session stops and the parse of the trace are this tool's own cost and are reported apart.
        var totalBytes = result.GetProperty("total_bytes").GetInt64();
        Assert.True(totalBytes >= 0);
        Assert.True(totalBytes < 16L * 1024 * 1024, $"an idle 1 s window must not count the tool's stop/parse cost: {totalBytes}");
        var toolOverhead = result.GetProperty("dotnet").GetProperty("tool_overhead_bytes").GetInt64();
        Assert.True(toolOverhead > 0, "the rundown and parse cost is measured and reported, not hidden");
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
            // The exact total is the process's allocation inside the window; the tool's own stop/parse cost is apart.
            Assert.True(result.GetProperty("dotnet").GetProperty("tool_overhead_bytes").GetInt64() > 0);
            Assert.True(result.GetProperty("dotnet").GetProperty("bytes_unattributed").GetInt64() >= 0);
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
        AllocProfileState.StopAndParseOverrideForTests = (_, _, _) => throw new InvalidOperationException("boom");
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
        await Task.CompletedTask; // keeps the signature the other allocation tests share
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
    [Fact]
    public async Task ticks_without_a_stack_are_reported_not_silently_dropped()
    {
        AllocProfileState.StopAndParseOverrideForTests = (_, _, _) => new AllocTraceResult(
            TickCount: 3,
            Ticks:
            [
                new AllocTick(100_000, "System.Byte[]", 0, 0, null),
                new AllocTick(100_000, "System.Byte[]", 0, 0, null),
                new AllocTick(50_000, "System.String", 0, 0, "MyApp.OrderService.Build"),
            ],
            TickBytes: 100_000,
            HeapCount: 1,
            HadStacks: true,
            Truncated: false,
            Error: null,
            TicksWithoutStack: 2,
            BytesUnattributed: 200_000);
        try
        {
            var result = JsonSerializer.SerializeToElement(await AllocProfileInspector.GetAllocProfile(1, 20), ToolResultFormatter.JsonOptions);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("error").ValueKind);
            Assert.Equal(1, result.GetProperty("sites").GetArrayLength());
            Assert.Equal("MyApp.OrderService.Build", result.GetProperty("sites")[0].GetProperty("function").GetString());
            // truncated keeps its contract meaning (more sites than limit); the unattributed bytes are said in message and dotnet.
            Assert.False(result.GetProperty("truncated").GetBoolean());
            Assert.Contains("without a usable calling stack", result.GetProperty("message").GetString());
            Assert.Contains("200000", result.GetProperty("message").GetString());
            Assert.Equal(2, result.GetProperty("dotnet").GetProperty("ticks_without_stack").GetInt32());
            Assert.Equal(200_000, result.GetProperty("dotnet").GetProperty("bytes_unattributed").GetInt64());
            Assert.Equal(50_000, result.GetProperty("dotnet").GetProperty("bytes_attributed").GetInt64());
            Assert.True(result.GetProperty("dotnet").GetProperty("stacks_missing").GetBoolean());
        }
        finally
        {
            AllocProfileState.StopAndParseOverrideForTests = null;
        }
    }

    [Fact]
    public async Task the_samplers_own_share_is_called_out_when_it_dominates_total_bytes()
    {
        var allSelf = new AllocTraceResult(
            TickCount: 2,
            Ticks:
            [
                new AllocTick(100_000, "System.Byte[]", 0, 0, "DebugAgents.EventPipeTraceSession.ReadLoopAsync"),
                new AllocTick(100_000, "System.Byte[]", 0, 0, "DebugAgents.EventPipeTraceSession.ReadLoopAsync"),
            ],
            TickBytes: 100_000,
            HeapCount: 1,
            HadStacks: true,
            Truncated: false,
            Error: null);

        // End to end: every tick is the sampler's own, sites stay empty and the message says so.
        AllocProfileState.StopAndParseOverrideForTests = (_, _, _) => allSelf;
        try
        {
            var result = JsonSerializer.SerializeToElement(await AllocProfileInspector.GetAllocProfile(1, 20), ToolResultFormatter.JsonOptions);
            Assert.Equal(200_000, result.GetProperty("dotnet").GetProperty("self_bytes_excluded").GetInt64());
            Assert.Empty(result.GetProperty("sites").EnumerateArray());
            Assert.Contains("came from the debug agent's own trace reading", result.GetProperty("message").GetString());
        }
        finally
        {
            AllocProfileState.StopAndParseOverrideForTests = null;
        }

        // More than half of total_bytes: said at the top level, with the numbers.
        var dominated = JsonSerializer.SerializeToElement(AllocProfileState.BuildAnswerForTests(allSelf, totalBytes: 300_000), ToolResultFormatter.JsonOptions);
        var message = dominated.GetProperty("message").GetString()!;
        Assert.Contains("this tool's own sampling mechanism", message);
        Assert.Contains("200000", message);
        Assert.Contains("300000", message);

        // A small own share: no such note.
        var minor = JsonSerializer.SerializeToElement(AllocProfileState.BuildAnswerForTests(allSelf, totalBytes: 10_000_000), ToolResultFormatter.JsonOptions);
        Assert.DoesNotContain("own sampling mechanism", minor.GetProperty("message").GetString() ?? "");
    }

    [Fact]
    public void a_stack_id_redefined_within_the_session_resolves_each_tick_to_the_stack_of_its_time()
    {
        // EventPipe reuses stack ids during a session. A tick must get the stack its id denoted when the
        // event was written, not the one a later StackBlock put under the same id.
        var trace = BuildTrace(
            stacksPerTick: [new[] { 0x1000UL }, new[] { 0x2000UL }],
            methods: [(0x1000, "A", "Foo"), (0x2000, "B", "Bar")]);
        var parsed = NetTraceParsing.NetTraceParser.ParseAllocationTicks(trace, false);
        Assert.Null(parsed.Error);
        Assert.Equal(2, parsed.TickCount);
        Assert.Equal("A.Foo", parsed.Ticks[0].LeafFrame);
        Assert.Equal("B.Bar", parsed.Ticks[1].LeafFrame);
        Assert.Equal(0, parsed.TicksWithoutStack);
    }

    [Fact]
    public void a_tick_whose_stack_passes_through_the_sampler_counts_as_the_samplers_own_whatever_its_leaf()
    {
        // The array pool hands the trace reader a fresh 64 KB block when the pool is empty: the leaf frame is
        // System.GC.AllocateUninitializedArray, but the allocation is the sampler's (its frame is deeper in the stack).
        var trace = BuildTrace(
            stacksPerTick: [new[] { 0x3000UL, 0x4000UL }],
            methods: [(0x3000, "System.GC", "AllocateUninitializedArrayWorker"), (0x4000, "DebugAgents.EventPipeTraceSession", "ReadLoopAsync")]);
        var parsed = NetTraceParsing.NetTraceParser.ParseAllocationTicks(trace, false);
        Assert.Null(parsed.Error);
        var tick = Assert.Single(parsed.Ticks);
        Assert.Equal("System.GC.AllocateUninitializedArrayWorker", tick.LeafFrame);
        Assert.True(tick.FromSampler);

        var answer = JsonSerializer.SerializeToElement(AllocProfileState.BuildAnswerForTests(parsed, totalBytes: 5_000_000), ToolResultFormatter.JsonOptions);
        Assert.Empty(answer.GetProperty("sites").EnumerateArray());
        Assert.Equal(100_000, answer.GetProperty("dotnet").GetProperty("self_bytes_excluded").GetInt64());
        Assert.Equal(0, answer.GetProperty("dotnet").GetProperty("bytes_attributed").GetInt64());
    }

    // A NetTrace v4 stream: metadata for GCAllocationTick (DotNETRuntime/10) and MethodDCStopVerbose
    // (Rundown/144); stack id 1 is (re)defined before every tick with the given frames; the rundown names the
    // given method ranges.
    private static byte[] BuildTrace(ulong[][] stacksPerTick, (ulong Start, string Ns, string Name)[] methods)
    {
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("Nettrace"u8);
        var sig = "!FastSerialization.1"u8;
        bw.Write((uint)sig.Length);
        bw.Write(sig);
        void Begin(string type)
        {
            bw.Write((byte)0x05);
            bw.Write((byte)0x05);
            bw.Write((byte)0x01);
            bw.Write(4u);
            bw.Write(4u);
            var name = Encoding.ASCII.GetBytes(type);
            bw.Write((uint)name.Length);
            bw.Write(name);
            bw.Write((byte)0x06);
        }
        void End() => bw.Write((byte)0x06);
        void Block(string type, byte[] body)
        {
            Begin(type);
            bw.Write(body.Length);
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            bw.Write(body);
            End();
        }

        Begin("Trace");
        bw.Write(new byte[16]);        // SYSTEMTIME
        bw.Write(0UL);                 // SyncTimeQPC
        bw.Write(1_000_000_000UL);     // QPCFreq
        bw.Write(8u);                  // PointerSize
        bw.Write(1u);                  // ProcessId
        bw.Write(1u);                  // NumberOfProcessors
        bw.Write(1_000_000u);          // ExpectedCPUSamplingRate
        End();

        static byte[] Utf16Z(string s) => Encoding.Unicode.GetBytes(s + "\0");

        static byte[] Envelope(uint metaId, uint stackId, byte[] payload)
        {
            var e = new MemoryStream();
            var w = new BinaryWriter(e);
            w.Write(metaId);
            w.Write(1u);                // sequence
            w.Write(0xAAAAUL);          // thread id
            w.Write(0xBBBBUL);          // capture thread id
            w.Write(0u);                // capture processor
            w.Write(stackId);
            w.Write(0UL);               // timestamp
            w.Write(new byte[32]);      // activity id + related activity id
            w.Write((uint)payload.Length);
            w.Write(payload);
            return e.ToArray();
        }

        // An uncompressed block: 20-byte header (header size, flags = 0, two timestamps) then the events.
        static byte[] BlockOf(params byte[][] events)
        {
            var b = new MemoryStream();
            var w = new BinaryWriter(b);
            w.Write((ushort)20);
            w.Write((ushort)0);
            w.Write(new byte[16]);
            foreach (var e in events) w.Write(e);
            return b.ToArray();
        }

        static byte[] Metadata(uint id, string provider, uint eventId, string name)
        {
            var p = new MemoryStream();
            var w = new BinaryWriter(p);
            w.Write(id);
            w.Write(Utf16Z(provider));
            w.Write(eventId);
            w.Write(Utf16Z(name));
            w.Write(0UL);               // keywords
            w.Write(4u);                // version
            w.Write(5u);                // level
            return p.ToArray();
        }

        static byte[] Tick(ulong bytes)
        {
            var p = new MemoryStream();
            var w = new BinaryWriter(p);
            w.Write((uint)bytes);       // AllocationAmount
            w.Write(0u);                // AllocationKind
            w.Write((ushort)1);         // ClrInstanceID
            w.Write(bytes);             // AllocationAmount64
            w.Write(0x77UL);            // TypeID
            w.Write(Utf16Z("System.Byte[]"));
            w.Write(0u);                // HeapIndex
            w.Write(0x88UL);            // Address
            w.Write(64UL);              // ObjectSize (V4)
            return p.ToArray();
        }

        static byte[] Method(ulong start, string ns, string name)
        {
            var p = new MemoryStream();
            var w = new BinaryWriter(p);
            w.Write(0x11UL);            // MethodID
            w.Write(0x22UL);            // ModuleID
            w.Write(start);             // MethodStartAddress
            w.Write(0x10u);             // MethodSize
            w.Write(0u);                // Token
            w.Write(0u);                // Flags
            w.Write(Utf16Z(ns));
            w.Write(Utf16Z(name));
            w.Write(Utf16Z(""));        // Signature
            return p.ToArray();
        }

        static byte[] StackBlock(uint firstId, params ulong[] ips)
        {
            var b = new MemoryStream();
            var w = new BinaryWriter(b);
            w.Write(firstId);
            w.Write(1u);                        // one stack
            w.Write(checked((uint)(ips.Length * 8))); // its size in bytes
            foreach (var ip in ips) w.Write(ip);
            return b.ToArray();
        }

        Block("MetadataBlock", BlockOf(
            Envelope(1, 0, Metadata(1, "Microsoft-Windows-DotNETRuntime", 10, "GCAllocationTick")),
            Envelope(2, 0, Metadata(2, "Microsoft-Windows-DotNETRuntimeRundown", 144, "MethodDCStopVerbose"))));
        for (var i = 0; i < stacksPerTick.Length; i++)
        {
            Block("StackBlock", StackBlock(1, stacksPerTick[i]));   // the same id, (re)defined before every tick
            Block("EventBlock", BlockOf(Envelope(1, 1, Tick((ulong)(i + 1) * 100_000))));
        }
        Block("EventBlock", BlockOf(methods.Select(m => Envelope(2, 0, Method(m.Start, m.Ns, m.Name))).ToArray()));
        bw.Write((byte)0x01);          // end of stream
        return ms.ToArray();
    }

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
