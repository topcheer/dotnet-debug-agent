using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// The cgroup paths, the platform, the netstat command and the HTTP tracker's clock are
// process-global static state: every test that touches them lives in one collection that
// never runs alongside another collection, and each test restores the defaults on disposal.
[CollectionDefinition("TriageTools", DisableParallelization = true)]
public sealed class TriageToolsCollection
{
}

[Collection("TriageTools")]
public class ResourceLimitsTests : IDisposable
{
    private static readonly string DefaultCgroupRoot = ResourceLimitsInspector.CgroupRoot;
    private static readonly string DefaultProcSelfCgroup = ResourceLimitsInspector.ProcSelfCgroup;
    private static readonly string DefaultPlatform = ResourceLimitsInspector.Platform;
    private static readonly string[] DefaultProcNetTcpPaths = ResourceLimitsInspector.ProcNetTcpPaths;
    private static readonly string[]? DefaultNetstatCommand = ResourceLimitsInspector.NetstatCommand;
    private static readonly int DefaultNetstatTimeout = ResourceLimitsInspector.NetstatTimeoutMs;

    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        ResourceLimitsInspector.CgroupRoot = DefaultCgroupRoot;
        ResourceLimitsInspector.ProcSelfCgroup = DefaultProcSelfCgroup;
        ResourceLimitsInspector.Platform = DefaultPlatform;
        ResourceLimitsInspector.ProcNetTcpPaths = DefaultProcNetTcpPaths;
        ResourceLimitsInspector.NetstatCommand = DefaultNetstatCommand;
        ResourceLimitsInspector.NetstatTimeoutMs = DefaultNetstatTimeout;
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-triage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    /// <summary>Points the inspector at a fake cgroup filesystem for one test.</summary>
    private string WithCgroup(Dictionary<string, string> files, string selfCgroup)
    {
        var root = TempDir();
        foreach (var (rel, content) in files)
        {
            var full = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        var selfPath = Path.Combine(root, "self", "cgroup");
        if (selfCgroup != "")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(selfPath)!);
            File.WriteAllText(selfPath, selfCgroup);
        }
        ResourceLimitsInspector.CgroupRoot = root;
        ResourceLimitsInspector.ProcSelfCgroup = selfPath;
        return root;
    }

    private static ToolRegistry Registry()
    {
        var registry = new ToolRegistry();
        registry.DiscoverTools(typeof(ResourceLimitsInspector).Assembly);
        return registry;
    }

    // Tools return objects with nullable fields; go through JSON like the engine does.
    private static JsonElement Execute(ToolRegistry registry, string tool, Dictionary<string, object>? args = null) =>
        JsonSerializer.SerializeToElement(registry.Execute(tool, args ?? new Dictionary<string, object>()));

    private static JsonElement Sub(JsonElement obj, string key)
    {
        Assert.Equal(JsonValueKind.Object, obj.GetProperty(key).ValueKind);
        return obj.GetProperty(key);
    }

    private static List<string> Warnings(JsonElement obj) =>
        obj.GetProperty("warnings").EnumerateArray().Select(w => w.GetString() ?? "").ToList();

    private static void WantWarnings(JsonElement obj, params string[] parts)
    {
        var joined = string.Join("\n", Warnings(obj));
        foreach (var part in parts)
            Assert.Contains(part, joined);
    }

    private static void AssertKeys(JsonElement obj, params string[] expected)
    {
        var actual = obj.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.Equal(expected.OrderBy(k => k, StringComparer.Ordinal).ToList(), actual);
    }

    private static void AssertNullFields(JsonElement obj)
    {
        foreach (var field in obj.EnumerateObject())
            Assert.Equal(JsonValueKind.Null, field.Value.ValueKind);
    }

    // ---------- get_resource_limits ----------

    [Fact]
    public void CgroupV2IsFullyReportedWithWarnings()
    {
        WithCgroup(new Dictionary<string, string>
        {
            ["app/cpu.max"] = "150000 100000",
            ["app/cpu.stat"] = "usage_usec 1000\nuser_usec 600\nnr_periods 100\nnr_throttled 10\nthrottled_usec 50000\n",
            ["app/cpu.pressure"] = "some avg10=1.25 avg60=0.50 avg300=0.10 total=1000000\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n",
            ["app/memory.max"] = "200000000",
            ["app/memory.current"] = "190000000",
            ["app/memory.peak"] = "195000000",
            ["app/memory.events"] = "low 0\nhigh 0\nmax 1\noom 1\noom_kill 2\n",
            ["app/memory.pressure"] = "some avg10=0.40 avg60=0.10 avg300=0.02 total=5000\n",
            ["app/io.pressure"] = "some avg10=0.10 avg60=0.02 avg300=0.00 total=200\n",
            ["app/pids.current"] = "50",
            ["app/pids.max"] = "100",
        }, "12:cpu,cpuacct:/x\n0::/app\n");

        var res = Execute(Registry(), "get_resource_limits");

        AssertKeys(res, "platform", "available", "cgroup_version", "cgroup_path", "cpu", "memory", "pids", "pressure", "rlimits", "warnings");
        Assert.Equal(DefaultPlatform, res.GetProperty("platform").GetString());
        Assert.True(res.GetProperty("available").GetBoolean());
        Assert.Equal("v2", res.GetProperty("cgroup_version").GetString());
        Assert.EndsWith("/app", res.GetProperty("cgroup_path").GetString());

        var cpu = Sub(res, "cpu");
        AssertKeys(cpu, "quota_cores", "quota_us", "period_us", "shares", "nr_periods", "nr_throttled", "throttled_ms", "throttle_ratio");
        Assert.Equal(1.5, cpu.GetProperty("quota_cores").GetDouble());
        Assert.Equal(150000, cpu.GetProperty("quota_us").GetInt64());
        Assert.Equal(100000, cpu.GetProperty("period_us").GetInt64());
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("shares").ValueKind);
        Assert.Equal(100, cpu.GetProperty("nr_periods").GetInt64());
        Assert.Equal(10, cpu.GetProperty("nr_throttled").GetInt64());
        Assert.Equal(50, cpu.GetProperty("throttled_ms").GetDouble());
        Assert.Equal(0.1, cpu.GetProperty("throttle_ratio").GetDouble());

        var mem = Sub(res, "memory");
        AssertKeys(mem, "limit_bytes", "usage_bytes", "max_usage_bytes", "usage_percent", "oom_kills");
        Assert.Equal(200000000, mem.GetProperty("limit_bytes").GetInt64());
        Assert.Equal(190000000, mem.GetProperty("usage_bytes").GetInt64());
        Assert.Equal(195000000, mem.GetProperty("max_usage_bytes").GetInt64());
        Assert.Equal(95, mem.GetProperty("usage_percent").GetDouble());
        Assert.Equal(2, mem.GetProperty("oom_kills").GetInt64());

        var pids = Sub(res, "pids");
        AssertKeys(pids, "current", "limit");
        Assert.Equal(50, pids.GetProperty("current").GetInt64());
        Assert.Equal(100, pids.GetProperty("limit").GetInt64());

        var pressure = Sub(res, "pressure");
        AssertKeys(pressure, "cpu_some_avg10", "memory_some_avg10", "io_some_avg10");
        Assert.Equal(1.25, pressure.GetProperty("cpu_some_avg10").GetDouble());
        Assert.Equal(0.40, pressure.GetProperty("memory_some_avg10").GetDouble());
        Assert.Equal(0.10, pressure.GetProperty("io_some_avg10").GetDouble());

        var rlimits = Sub(res, "rlimits");
        AssertKeys(rlimits, "open_files_soft", "open_files_hard");
        Assert.Equal(JsonValueKind.Null, rlimits.GetProperty("open_files_soft").ValueKind);
        Assert.Equal(JsonValueKind.Null, rlimits.GetProperty("open_files_hard").ValueKind);

        WantWarnings(res, "CPU throttled in 10% of periods (50 ms stalled so far)", "Memory at 95% of the cgroup limit (190000000 of 200000000 bytes)", "2 OOM kill(s) recorded for this cgroup");
        Assert.Equal(3, Warnings(res).Count);
    }

    [Fact]
    public void CgroupV2UnlimitedHasNoQuotaAndNoPercent()
    {
        WithCgroup(new Dictionary<string, string>
        {
            ["app/cpu.max"] = "max 100000",
            ["app/memory.max"] = "max",
            ["app/memory.current"] = "1000",
            ["app/pids.max"] = "max",
            ["app/pids.current"] = "7",
        }, "0::/app\n");

        var res = Execute(Registry(), "get_resource_limits");
        var cpu = Sub(res, "cpu");
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("quota_us").ValueKind);
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("quota_cores").ValueKind);
        Assert.Equal(100000, cpu.GetProperty("period_us").GetInt64());
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("throttle_ratio").ValueKind);
        var mem = Sub(res, "memory");
        Assert.Equal(JsonValueKind.Null, mem.GetProperty("limit_bytes").ValueKind);
        Assert.Equal(JsonValueKind.Null, mem.GetProperty("usage_percent").ValueKind);
        Assert.Equal(1000, mem.GetProperty("usage_bytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, mem.GetProperty("max_usage_bytes").ValueKind); // memory.peak missing on older kernels
        Assert.Equal(JsonValueKind.Null, Sub(res, "pids").GetProperty("limit").ValueKind);
        Assert.Equal(7, Sub(res, "pids").GetProperty("current").GetInt64());
        Assert.Empty(Warnings(res));
    }

    [Fact]
    public void CgroupV1UnlimitedUsesSentinelAndCombinedMountName()
    {
        WithCgroup(new Dictionary<string, string>
        {
            ["cpu,cpuacct/app/cpu.cfs_quota_us"] = "-1",
            ["cpu,cpuacct/app/cpu.cfs_period_us"] = "100000",
            ["cpu,cpuacct/app/cpu.shares"] = "512",
            ["cpu,cpuacct/app/cpu.stat"] = "nr_periods 50\nnr_throttled 0\nthrottled_time 0\n",
            ["memory/app/memory.limit_in_bytes"] = "9223372036854771712",
            ["memory/app/memory.usage_in_bytes"] = "123456",
            ["memory/app/memory.max_usage_in_bytes"] = "400000",
            ["memory/app/memory.oom_control"] = "oom_kill_disable 0\nunder_oom 0\noom_kill 3\n",
            ["pids/app/pids.current"] = "10",
            ["pids/app/pids.max"] = "max",
        }, "3:cpu,cpuacct:/app\n4:blkio:/app\n5:memory:/app\n6:pids:/app\n");

        var res = Execute(Registry(), "get_resource_limits");

        Assert.Equal("v1", res.GetProperty("cgroup_version").GetString());
        Assert.EndsWith("cpu,cpuacct/app", res.GetProperty("cgroup_path").GetString());
        var cpu = Sub(res, "cpu");
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("quota_us").ValueKind);
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("quota_cores").ValueKind);
        Assert.Equal(100000, cpu.GetProperty("period_us").GetInt64());
        Assert.Equal(512, cpu.GetProperty("shares").GetInt64());
        Assert.Equal(50, cpu.GetProperty("nr_periods").GetInt64());
        Assert.Equal(0, cpu.GetProperty("nr_throttled").GetInt64());
        Assert.Equal(0, cpu.GetProperty("throttled_ms").GetDouble());
        Assert.Equal(0, cpu.GetProperty("throttle_ratio").GetDouble());
        var mem = Sub(res, "memory");
        Assert.Equal(JsonValueKind.Null, mem.GetProperty("limit_bytes").ValueKind);
        Assert.Equal(JsonValueKind.Null, mem.GetProperty("usage_percent").ValueKind);
        Assert.Equal(123456, mem.GetProperty("usage_bytes").GetInt64());
        Assert.Equal(400000, mem.GetProperty("max_usage_bytes").GetInt64());
        Assert.Equal(3, mem.GetProperty("oom_kills").GetInt64());
        var pids = Sub(res, "pids");
        Assert.Equal(10, pids.GetProperty("current").GetInt64());
        Assert.Equal(JsonValueKind.Null, pids.GetProperty("limit").ValueKind); // "max" = unlimited
        // Pressure is v2 only.
        AssertNullFields(Sub(res, "pressure"));
        Assert.Equal(new[] { "3 OOM kill(s) recorded for this cgroup" }, Warnings(res));
    }

    [Fact]
    public void CgroupV1ThrottlingIsConvertedFromNanoseconds()
    {
        WithCgroup(new Dictionary<string, string>
        {
            // The combined mount is absent: fall back to the plain "cpu" mount.
            ["cpu/app/cpu.cfs_quota_us"] = "300000",
            ["cpu/app/cpu.cfs_period_us"] = "100000",
            ["cpu/app/cpu.stat"] = "nr_periods 200\nnr_throttled 20\nthrottled_time 2500000\n",
            ["pids/app/pids.current"] = "95",
            ["pids/app/pids.max"] = "100",
        }, "3:cpu,cpuacct:/app\n6:pids:/app\n");

        var res = Execute(Registry(), "get_resource_limits");

        var cpu = Sub(res, "cpu");
        Assert.Equal(3.0, cpu.GetProperty("quota_cores").GetDouble());
        Assert.Equal(300000, cpu.GetProperty("quota_us").GetInt64());
        Assert.Equal(2.5, cpu.GetProperty("throttled_ms").GetDouble());
        Assert.Equal(0.1, cpu.GetProperty("throttle_ratio").GetDouble());
        WantWarnings(res, "CPU throttled in 10% of periods (2.5 ms stalled so far)", "95 of 100 allowed processes/threads in use");
        Assert.Equal(2, Warnings(res).Count);
    }

    [Fact]
    public void UnavailableReportsReasonAndNullFields()
    {
        WithCgroup(new Dictionary<string, string>(), "");

        var res = Execute(Registry(), "get_resource_limits");

        Assert.False(res.GetProperty("available").GetBoolean());
        Assert.Equal("no cgroup found: container limits are only visible inside Linux cgroups (v1 or v2)", res.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, res.GetProperty("cgroup_version").ValueKind);
        Assert.Equal(JsonValueKind.Null, res.GetProperty("cgroup_path").ValueKind);
        foreach (var key in new[] { "cpu", "memory", "pids", "pressure", "rlimits" })
            AssertNullFields(Sub(res, key));
        Assert.Empty(Warnings(res));
    }

    [Fact]
    public void PartialCgroupToleratesMissingFiles()
    {
        var root = WithCgroup(new Dictionary<string, string> { ["app/note"] = "nothing useful" }, "0::/app");
        // The "peak" file exists but is unreadable garbage: parsed as missing, not as zero.
        File.WriteAllText(Path.Combine(root, "app", "memory.current"), "not-a-number");
        Directory.CreateDirectory(Path.Combine(root, "app", "memory.max"));

        var res = Execute(Registry(), "get_resource_limits");

        Assert.True(res.GetProperty("available").GetBoolean());
        Assert.Equal("v2", res.GetProperty("cgroup_version").GetString());
        foreach (var key in new[] { "cpu", "memory", "pids", "pressure" })
            AssertNullFields(Sub(res, key));
        Assert.Empty(Warnings(res));
    }

    [Fact]
    public void WithoutProcfsAV2RootWithControllersIsDetected()
    {
        var root = WithCgroup(new Dictionary<string, string>
        {
            ["cgroup.controllers"] = "cpuset cpu io memory hugetlb pids",
            ["cpu.max"] = "50000 100000",
            ["memory.max"] = "268435456",
        }, "");
        ResourceLimitsInspector.ProcSelfCgroup = Path.Combine(root, "missing", "cgroup");

        var res = Execute(Registry(), "get_resource_limits");

        Assert.True(res.GetProperty("available").GetBoolean());
        Assert.Equal("v2", res.GetProperty("cgroup_version").GetString());
        Assert.Equal(root, res.GetProperty("cgroup_path").GetString());
        Assert.Equal(0.5, Sub(res, "cpu").GetProperty("quota_cores").GetDouble());
        Assert.Equal(268435456, Sub(res, "memory").GetProperty("limit_bytes").GetInt64());
        // A limit without a readable memory.current yields 0 %, not null (null means unlimited).
        Assert.Equal(0, Sub(res, "memory").GetProperty("usage_percent").GetDouble());
        Assert.Equal(JsonValueKind.Null, Sub(res, "memory").GetProperty("usage_bytes").ValueKind);
    }

    // ---------- TCP parsers ----------

    [Theory]
    [InlineData("0100007F:0BB8", "127.0.0.1", "3000")]
    [InlineData("00000000:0000", "0.0.0.0", "0")]
    [InlineData("00000000000000000000000001000000:1F90", "::1", "8080")]
    [InlineData("0000000000000000FFFF00000100007F:0035", "127.0.0.1", "53")]
    public void ParseProcAddrDecodesLittleEndianWords(string input, string wantIp, string wantPort)
    {
        var (ip, port, ok) = ResourceLimitsInspector.ParseProcAddr(input);

        Assert.True(ok);
        Assert.Equal(wantIp, ip);
        Assert.Equal(wantPort, port);
    }

    [Theory]
    [InlineData("zz:1")]
    [InlineData("0100007G:0BB8")]
    [InlineData("0100007F0")]
    [InlineData("0100007F:zz")]
    [InlineData("0100007F")]
    [InlineData("0100007F0100007F01:0001")]
    public void ParseProcAddrRejectsInvalidInput(string input)
    {
        Assert.False(ResourceLimitsInspector.ParseProcAddr(input).Ok);
    }

    [Fact]
    public void ParseProcNetTcpSkipsHeaderAndGarbage()
    {
        var path = Path.Combine(TempDir(), "tcp");
        File.WriteAllText(path,
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
            "   0: 0100007F:0BB8 0A0A0A0A:1538 01 00000000:00000000 00:00000000 00000000 1000        0 12345 1\n" +
            "   1: 0100007F:0BB8 0A0A0A0A:1538 08 00000000:00000000 00:00000000 00000000 1000        0 12346 1\n" +
            "   2: 0100007F:C350 0A0A0A0A:1538 06 00000000:00000000 00:00000000 00000000 1000        0 12347 1\n" +
            "   3: 00000000:0BB8 00000000:0000 0A 00000000:00000000 00:00000000 00000000 1000        0 12348 1\n" +
            "   4: 00000000000000000000000001000000:1F90 00000000000000000000000001000000:1F91 01 00:00000000 00000000 00:00000000 00000000 1000 0 12349 1\n" +
            "garbage line\n");

        var conns = ResourceLimitsInspector.ParseProcNetTcp(path);

        Assert.Equal(new[]
        {
            "127.0.0.1:3000 -> 10.10.10.10:5432 ESTABLISHED",
            "127.0.0.1:3000 -> 10.10.10.10:5432 CLOSE_WAIT",
            "127.0.0.1:50000 -> 10.10.10.10:5432 TIME_WAIT",
            "0.0.0.0:3000 -> 0.0.0.0:0 LISTEN",
            "[::1]:8080 -> [::1]:8081 ESTABLISHED",
        }, conns.Select(c => $"{c.Local} -> {c.Remote} {c.State}").ToArray());
        Assert.Empty(ResourceLimitsInspector.ParseProcNetTcp(Path.Combine(TempDir(), "missing")));
    }

    [Fact]
    public void ParseNetstatHandlesMacAndWindowsLayouts()
    {
        var mac =
            "Active Internet connections\nProto Recv-Q Send-Q  Local Address          Foreign Address        (state)\n" +
            "tcp4       0      0  127.0.0.1.5432         10.0.0.5.52341         ESTABLISHED\n" +
            "tcp6       0      0  ::1.5432              ::1.52341              CLOSE_WAIT\n" +
            "tcp4      0      0  *.3000                *.*                   LISTEN\n" +
            "udp4       0      0  *.*                   *.*\n";
        var win =
            "\nActive Connections\n\n  Proto  Local Address          Foreign Address        State\n" +
            "  TCP    127.0.0.1:5432         10.0.0.5:52341          ESTABLISHED\n" +
            "  TCP    [::1]:3000             [::1]:52341              LISTEN\n";

        var got = ResourceLimitsInspector.ParseNetstat(mac);
        Assert.Equal(new[]
        {
            ("127.0.0.1:5432", "10.0.0.5:52341", "ESTABLISHED"),
            ("::1:5432", "::1:52341", "CLOSE_WAIT"),
            ("", "", "LISTEN"),
        }, got.Select(c => (c.Local, c.Remote, c.State)).ToArray());

        got = ResourceLimitsInspector.ParseNetstat(win);
        Assert.Equal(2, got.Count);
        Assert.Equal("10.0.0.5:52341", got[0].Remote);
        Assert.Equal("[::1]:3000", got[1].Local);
        Assert.Empty(ResourceLimitsInspector.ParseNetstat(""));
    }

    [Fact]
    public void SummarizeTcpCountsStatesAndRanksRemotes()
    {
        var conns = new List<ResourceLimitsInspector.TcpConn>();
        for (var i = 0; i < 60; i++)
            conns.Add(new("10.0.0.2:40000", "10.0.0.9:5432", "CLOSE_WAIT"));
        for (var i = 0; i < 3; i++)
            conns.Add(new("10.0.0.2:40001", "10.0.0.9:6379", "ESTABLISHED"));
        conns.Add(new("0.0.0.0:3000", "0.0.0.0:0", "LISTEN"));

        var summary = ResourceLimitsInspector.SummarizeTcp(conns, 1);

        Assert.Equal(64, summary.Total);
        Assert.Equal(60, summary.ByState["CLOSE_WAIT"]);
        Assert.Equal(3, summary.ByState["ESTABLISHED"]);
        Assert.Equal(1, summary.ByState["LISTEN"]);
        var top = Assert.Single(summary.TopRemoteEndpoints);
        Assert.Equal("10.0.0.9:5432", top.RemoteAddress);
        Assert.Equal(60, top.Count);
        Assert.Equal(new[] { "60 sockets in CLOSE_WAIT: the application is not closing connections (possible leak)" }, summary.Warnings);

        // Listening sockets are counted in by_state but never appear as remote endpoints.
        Assert.Equal(2, ResourceLimitsInspector.SummarizeTcp(conns, 10).TopRemoteEndpoints.Count);

        var none = ResourceLimitsInspector.SummarizeTcp(Array.Empty<ResourceLimitsInspector.TcpConn>(), 10);
        Assert.Equal(0, none.Total);
        Assert.Empty(none.Warnings);
    }

    [Fact]
    public void SummarizeTcpRanksByCountThenAddressAndWarnsOnTimeWaitAndHotRemote()
    {
        var conns = new List<ResourceLimitsInspector.TcpConn>();
        for (var i = 0; i < 1000; i++)
            conns.Add(new($"10.0.0.2:{40000 + i}", "10.0.0.9:5432", "TIME_WAIT"));
        for (var i = 0; i < 5; i++)
            conns.Add(new($"10.0.0.2:{45000 + i}", "10.0.0.9:6379", "ESTABLISHED"));
        for (var i = 0; i < 5; i++)
            conns.Add(new($"10.0.0.2:{46000 + i}", "10.0.0.1:80", "ESTABLISHED"));

        var summary = ResourceLimitsInspector.SummarizeTcp(conns, 10);

        // 5 vs 5: tie broken by address ascending.
        Assert.Equal(new[] { "10.0.0.9:5432", "10.0.0.1:80", "10.0.0.9:6379" }, summary.TopRemoteEndpoints.Select(t => t.RemoteAddress).ToArray());
        Assert.Equal(new[]
        {
            "1000 sockets in TIME_WAIT: high churn of short-lived connections may exhaust ephemeral ports",
            "1000 connections to 10.0.0.9:5432",
        }, summary.Warnings);

        // Below the thresholds: no warning at all, and the hot-remote check only looks at the top entry.
        var quiet = new List<ResourceLimitsInspector.TcpConn>();
        for (var i = 0; i < 49; i++) quiet.Add(new($"10.0.0.2:{40000 + i}", "10.0.0.9:5432", "CLOSE_WAIT"));
        for (var i = 0; i < 199; i++) quiet.Add(new($"10.0.0.3:{40000 + i}", "10.0.0.9:6379", "ESTABLISHED"));
        Assert.Empty(ResourceLimitsInspector.SummarizeTcp(quiet, 10).Warnings);
    }

    // ---------- get_tcp_connection_states ----------

    private const string ProcNetTcpFixture =
        "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
        "   0: 0100007F:0BB8 0A0A0A0A:1538 01 00000000:00000000 00:00000000 00000000 1000        0 12345 1\n" +
        "   1: 0100007F:0BB8 0A0A0A0A:1538 08 00000000:00000000 00:00000000 00000000 1000        0 12346 1\n" +
        "   2: 0100007F:C350 0A0A0A0A:1538 06 00000000:00000000 00:00000000 00000000 1000        0 12347 1\n" +
        "   3: 00000000:0BB8 00000000:0000 0A 00000000:00000000 00:00000000 00000000 1000        0 12348 1\n";

    [Fact]
    public void TcpToolReadsProcfsOnLinux()
    {
        var dir = TempDir();
        var tcp = Path.Combine(dir, "tcp");
        var tcp6 = Path.Combine(dir, "tcp6");
        File.WriteAllText(tcp, ProcNetTcpFixture);
        File.WriteAllText(tcp6,
            "  sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
            "   0: 00000000000000000000000001000000:1F90 0000000000000000FFFF00000A000005:1F91 01 00000000:00000000 00:00000000 00000000 1000        0 1 1\n");
        ResourceLimitsInspector.Platform = "linux";
        ResourceLimitsInspector.ProcNetTcpPaths = new[] { tcp, tcp6 };

        var res = Execute(Registry(), "get_tcp_connection_states", new Dictionary<string, object> { ["limit"] = 1 });

        AssertKeys(res, "platform", "available", "source", "total", "by_state", "top_remote_endpoints", "warnings");
        Assert.Equal("linux", res.GetProperty("platform").GetString());
        Assert.True(res.GetProperty("available").GetBoolean());
        Assert.Equal("procfs", res.GetProperty("source").GetString());
        Assert.Equal(5, res.GetProperty("total").GetInt32());
        var byState = Sub(res, "by_state");
        Assert.Equal(2, byState.GetProperty("ESTABLISHED").GetInt32());
        Assert.Equal(1, byState.GetProperty("CLOSE_WAIT").GetInt32());
        Assert.Equal(1, byState.GetProperty("TIME_WAIT").GetInt32());
        Assert.Equal(1, byState.GetProperty("LISTEN").GetInt32());
        var top = res.GetProperty("top_remote_endpoints");
        var only = Assert.Single(top.EnumerateArray());
        Assert.Equal("10.10.10.10:5432", only.GetProperty("remote_address").GetString());
        Assert.Equal(3, only.GetProperty("count").GetInt32());
        Assert.Empty(res.GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public void TcpToolProcfsWithoutSocketsIsUnavailableWithReason()
    {
        ResourceLimitsInspector.Platform = "linux";
        ResourceLimitsInspector.ProcNetTcpPaths = new[] { Path.Combine(TempDir(), "tcp") };

        var res = Execute(Registry(), "get_tcp_connection_states");

        Assert.False(res.GetProperty("available").GetBoolean());
        Assert.Equal("procfs", res.GetProperty("source").GetString());
        Assert.Equal("no TCP sockets found in procfs", res.GetProperty("reason").GetString());
        Assert.Equal(0, res.GetProperty("total").GetInt32());
        Assert.Empty(Sub(res, "by_state").EnumerateObject());
        Assert.Empty(res.GetProperty("top_remote_endpoints").EnumerateArray());
    }

    [Fact]
    public void TcpToolNetstatEmptyOutputIsUnavailableNotZeroConnections()
    {
        if (OperatingSystem.IsWindows()) return;

        var empty = Path.Combine(TempDir(), "netstat-empty.txt");
        File.WriteAllText(empty, "Active Internet connections\nProto Recv-Q Send-Q  Local Address\n");
        ResourceLimitsInspector.Platform = "darwin";
        ResourceLimitsInspector.NetstatCommand = new[] { "cat", empty };

        var res = Execute(Registry(), "get_tcp_connection_states");

        Assert.False(res.GetProperty("available").GetBoolean());
        Assert.Equal("netstat", res.GetProperty("source").GetString());
        Assert.Equal("netstat returned no TCP sockets (the TCP table may be hidden by a sandbox or OS policy)", res.GetProperty("reason").GetString());
        Assert.Equal(0, res.GetProperty("total").GetInt32());
    }

    [Fact]
    public void TcpToolNetstatCommandFailureIsReportedNotThrown()
    {
        var dir = TempDir();
        var mac = Path.Combine(dir, "netstat-mac.txt");
        File.WriteAllText(mac,
            "Active Internet connections\nProto Recv-Q Send-Q  Local Address          Foreign Address        (state)\n" +
            "tcp4       0      0  127.0.0.1.5432         10.0.0.5.52341         ESTABLISHED\n" +
            "tcp4       0      0  127.0.0.1.5433         10.0.0.5.52341         ESTABLISHED\n" +
            "tcp4       0      0  127.0.0.1.5434         10.0.0.6.80           CLOSE_WAIT\n");
        ResourceLimitsInspector.Platform = "darwin";

        // The fixed command is whatever the static field holds; no tool parameter reaches it.
        ResourceLimitsInspector.NetstatCommand = new[] { "/nonexistent/netstat-binary" };
        var failed = Execute(Registry(), "get_tcp_connection_states");
        Assert.False(failed.GetProperty("available").GetBoolean());
        Assert.StartsWith("netstat failed:", failed.GetProperty("reason").GetString());
        Assert.Equal("netstat", failed.GetProperty("source").GetString());

        ResourceLimitsInspector.NetstatCommand = new[] { Path.Combine(dir, "netstat-no-perm") };
        File.WriteAllText(ResourceLimitsInspector.NetstatCommand[0], "not executable");
        var denied = Execute(Registry(), "get_tcp_connection_states");
        Assert.StartsWith("netstat failed:", denied.GetProperty("reason").GetString());

        if (!OperatingSystem.IsWindows())
        {
            // A hung command is abandoned after the timeout instead of blocking the tool.
            ResourceLimitsInspector.NetstatCommand = new[] { "sleep", "5" };
            ResourceLimitsInspector.NetstatTimeoutMs = 200;
            var started = DateTime.UtcNow;
            var timedOut = Execute(Registry(), "get_tcp_connection_states");
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
            Assert.StartsWith("netstat failed:", timedOut.GetProperty("reason").GetString());
            Assert.Contains("timed out after 200 ms", timedOut.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public void TcpToolOnUnsupportedPlatformExplainsTheLimit()
    {
        ResourceLimitsInspector.Platform = "freebsd";

        var res = Execute(Registry(), "get_tcp_connection_states");

        Assert.False(res.GetProperty("available").GetBoolean());
        Assert.Equal("", res.GetProperty("source").GetString());
        Assert.Equal("TCP connection states are only available on Linux, macOS and Windows", res.GetProperty("reason").GetString());
    }

    [Fact]
    public void TcpToolRunsOnThisPlatform()
    {
        var res = Execute(Registry(), "get_tcp_connection_states", new Dictionary<string, object> { ["limit"] = 3 });

        Assert.Equal(DefaultPlatform, res.GetProperty("platform").GetString());
        Assert.Contains(res.GetProperty("available").ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });
        if (res.GetProperty("available").GetBoolean())
        {
            Assert.Equal(JsonValueKind.Object, res.GetProperty("by_state").ValueKind);
            Assert.InRange(res.GetProperty("top_remote_endpoints").GetArrayLength(), 0, 3);
            Assert.False(res.TryGetProperty("reason", out _));
        }
        else
        {
            Assert.False(string.IsNullOrEmpty(res.GetProperty("reason").GetString()));
        }
    }

    // 12 established sockets to 10.0.0.1 .. 10.0.0.12:5432, one line each.
    private static string ProcNetTcpManyRemotes()
    {
        var sb = new System.Text.StringBuilder(
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n");
        for (var i = 1; i <= 12; i++)
            sb.Append($"   {i}: 0100007F:C350 {i:X2}00000A:1538 01 00000000:00000000 00:00000000 00000000 1000        0 {1000 + i} 1\n");
        return sb.ToString();
    }

    [Fact]
    public void TcpToolDefaultsToLimitTenAndIgnoresNonPositiveLimits()
    {
        var conns = new List<ResourceLimitsInspector.TcpConn>();
        for (var i = 0; i < 15; i++)
            conns.Add(new($"10.0.0.2:{40000 + i}", $"10.0.0.{i + 1}:5432", "ESTABLISHED"));
        Assert.Equal(10, ResourceLimitsInspector.SummarizeTcp(conns, 10).TopRemoteEndpoints.Count);
        Assert.Equal(11, ResourceLimitsInspector.SummarizeTcp(conns, 11).TopRemoteEndpoints.Count);
        Assert.Single(ResourceLimitsInspector.SummarizeTcp(conns, 1).TopRemoteEndpoints);

        var dir = TempDir();
        var tcp = Path.Combine(dir, "tcp");
        File.WriteAllText(tcp, ProcNetTcpManyRemotes());
        ResourceLimitsInspector.Platform = "linux";
        ResourceLimitsInspector.ProcNetTcpPaths = new[] { tcp };
        var registry = Registry();

        // No limit, 0 and a negative limit all mean the default of 10; 3 truncates to 3.
        Assert.Equal(10, Execute(registry, "get_tcp_connection_states").GetProperty("top_remote_endpoints").GetArrayLength());
        Assert.Equal(10, Execute(registry, "get_tcp_connection_states", new Dictionary<string, object> { ["limit"] = 0 }).GetProperty("top_remote_endpoints").GetArrayLength());
        Assert.Equal(10, Execute(registry, "get_tcp_connection_states", new Dictionary<string, object> { ["limit"] = -5 }).GetProperty("top_remote_endpoints").GetArrayLength());
        var three = Execute(registry, "get_tcp_connection_states", new Dictionary<string, object> { ["limit"] = 3 });
        Assert.Equal(12, three.GetProperty("total").GetInt32()); // total is before truncation
        Assert.Equal(3, three.GetProperty("top_remote_endpoints").GetArrayLength());

        // The schema exposes a non-required integer "limit".
        var schema = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
            .Single(s => s.GetProperty("function").GetProperty("name").GetString() == "get_tcp_connection_states")
            .GetProperty("function").GetProperty("parameters");
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("limit").GetProperty("type").GetString());
        Assert.Empty(schema.GetProperty("required").EnumerateArray());
    }

    // ---------- registry wiring ----------

    [Fact]
    public void NewToolsAreReadOnlyAndRegisteredWithContractParameterNames()
    {
        _ = new DebugEngine(TestHostFactory.HardeningConfig(_ => { }));

        var registry = GlobalRegistry.Instance;
        var schemas = JsonSerializer.SerializeToElement(registry.AllSchemas()).EnumerateArray()
            .ToDictionary(s => s.GetProperty("function").GetProperty("name").GetString()!, s => s.GetProperty("function"));

        var expected = new Dictionary<string, (string[] ParamNames, string[] ParamTypes)>
        {
            ["get_resource_limits"] = (Array.Empty<string>(), Array.Empty<string>()),
            ["get_tcp_connection_states"] = (new[] { "limit" }, new[] { "integer" }),
            ["get_active_requests"] = (new[] { "limit", "min_duration_ms" }, new[] { "integer", "number" }),
            ["get_slow_requests"] = (new[] { "threshold_ms" }, new[] { "number" }),
        };
        foreach (var (name, (paramNames, paramTypes)) in expected)
        {
            var tool = registry.Get(name);
            Assert.NotNull(tool);
            Assert.False(tool.Mutating);
            Assert.Contains(name, registry.OfferedNames());

            var parameters = schemas[name].GetProperty("parameters");
            var properties = parameters.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            Assert.Equal(paramNames.OrderBy(p => p, StringComparer.Ordinal), properties.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.All(properties, p => Assert.Equal(paramTypes[Array.IndexOf(paramNames, p.Key)], p.Value.GetProperty("type").GetString()));
            Assert.Empty(parameters.GetProperty("required").EnumerateArray());
        }
    }

    [Fact]
    public async Task NewToolsAreListedByTheAgentToolsEndpoint()
    {
        await using var agent = await TestHostFactory.CreateAsync();

        var response = await agent.Client.GetAsync("/agent/api/tools");

        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = json.RootElement.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToHashSet();
        Assert.All(new[] { "get_resource_limits", "get_tcp_connection_states", "get_active_requests", "get_slow_requests" }, name => Assert.Contains(name, names));
    }
}
