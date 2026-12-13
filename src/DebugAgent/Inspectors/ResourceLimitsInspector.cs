using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace DebugAgents;

/// <summary>
/// Resource limits inspector: answers "is this process starved?" without shell
/// access. Reads the cgroup (v2 and v1) CPU / memory / pids limits and counters,
/// pressure stall information, and the host's TCP socket states. Everything here is
/// read-only: nothing is written and no tool parameter ever reaches a command line.
/// </summary>
public static class ResourceLimitsInspector
{
    // Filesystem, platform and command locations. Static so the tests can point them at a fake tree.
    internal static string Platform = DetectPlatform();
    internal static string CgroupRoot = "/sys/fs/cgroup";
    internal static string ProcSelfCgroup = "/proc/self/cgroup";
    internal static string[] ProcNetTcpPaths = { "/proc/net/tcp", "/proc/net/tcp6" };
    internal static string[]? NetstatCommand = NetstatCommandFor(Platform);
    internal static int NetstatTimeoutMs = 2000;

    // cgroup v1 reports "no limit" as a huge sentinel.
    private const long UnlimitedBytes = 1L << 60;

    [DebugTool("get_resource_limits", "CPU/memory/pids limits of this process's cgroup (container quota), CPU throttling, OOM kills, pressure stall info and the open-files rlimit, with headroom warnings")]
    public static object GetResourceLimits() => CollectResourceLimits();

    [DebugTool("get_tcp_connection_states", "TCP sockets of the host by state (ESTABLISHED, CLOSE_WAIT, TIME_WAIT, ...) and the busiest remote endpoints; CLOSE_WAIT growth signals a connection leak")]
    public static object GetTcpConnectionStates(
        [ToolParam("Max remote endpoints to return (default 10, max 100)", Required = false)] int limit = 10)
        => CollectTcpStates(Math.Clamp(limit > 0 ? limit : 10, 1, 100));

    // ---------- platform ----------

    /// <summary>Go-style OS name ("linux", "darwin", "windows") so every port reports the same value.</summary>
    internal static string DetectPlatform() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "darwin"
        : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
        : "unknown";

    private static string PlatformName() => Platform;

    private static string[]? NetstatCommandFor(string platform) => platform switch
    {
        "darwin" => new[] { "/usr/sbin/netstat", "-an", "-p", "tcp" },
        "windows" => new[] { "netstat", "-an", "-p", "TCP" },
        _ => null,
    };

    // filepath.Join semantics (a rooted second part does not replace the first).
    private static string JoinPath(string a, string b) => a.TrimEnd('/') + "/" + b.TrimStart('/');

    private static bool IsDir(string path)
    {
        try { return Directory.Exists(path); }
        catch { return false; }
    }

    private static double Round2(double v) => Math.Floor(v * 100 + 0.5) / 100;

    // Cultures with a decimal comma must not leak into warning text.
    private static string Fmt(FormattableString s) => FormattableString.Invariant(s);

    // ---------- cgroup detection ----------

    /// <summary>Directories holding the controller files of the current process; empty = not available.</summary>
    internal sealed record CgroupPaths(string Version, string CpuDir, string MemDir, string PidsDir);

    /// <summary>Locates this process's cgroup directories from /proc/self/cgroup.</summary>
    internal static CgroupPaths DetectCgroup()
    {
        string data;
        try { data = File.ReadAllText(ProcSelfCgroup); }
        catch
        {
            // Without procfs only a v2 root with controllers is usable.
            var root = CgroupRoot;
            if (IsDir(root) && File.Exists(JoinPath(root, "cgroup.controllers")))
                return new CgroupPaths("v2", root, root, root);
            return new CgroupPaths("", "", "", "");
        }

        var p = new CgroupPaths("", "", "", "");
        var cpuMount = "";
        var cpuRel = "";
        var memRel = "";
        var pidsRel = "";
        foreach (var line in data.Split('\n'))
        {
            var parts = line.Split(':', 3);
            if (parts.Length != 3) continue;
            if (parts[0] == "0") // unified hierarchy
            {
                var dir = CgroupDir(parts[2]);
                if (dir != "")
                    return new CgroupPaths("v2", dir, dir, dir);
                continue;
            }
            foreach (var ctrl in parts[1].Split(','))
            {
                switch (ctrl)
                {
                    case "cpu":
                    case "cpuacct":
                        if (cpuMount == "")
                        {
                            cpuMount = parts[1];
                            cpuRel = parts[2];
                        }
                        break;
                    case "memory":
                        memRel = parts[2];
                        break;
                    case "pids":
                        pidsRel = parts[2];
                        break;
                }
            }
        }

        if (cpuMount != "")
            p = p with { CpuDir = CgroupV1Dir(cpuMount.Split(','), cpuRel) };
        p = p with { MemDir = CgroupV1Dir(new[] { "memory" }, memRel), PidsDir = CgroupV1Dir(new[] { "pids" }, pidsRel) };
        if (p.CpuDir != "" || p.MemDir != "")
            p = p with { Version = "v1" };
        return p;
    }

    /// <summary>Maps a unified-hierarchy path to a directory under <see cref="CgroupRoot"/>.</summary>
    private static string CgroupDir(string rel)
    {
        if (rel == "") return "";
        var dir = JoinPath(CgroupRoot, rel);
        return IsDir(dir) ? dir : "";
    }

    /// <summary>
    /// Finds the mount directory for a v1 controller, trying the combined mount name
    /// first (e.g. "cpu,cpuacct") and then the first controller alone.
    /// </summary>
    private static string CgroupV1Dir(string[] controllers, string rel)
    {
        if (controllers.Length == 0 || rel == "") return "";
        foreach (var name in new[] { string.Join(",", controllers), controllers[0] })
        {
            var dir = JoinPath(JoinPath(CgroupRoot, name), rel);
            if (IsDir(dir)) return dir;
        }
        return "";
    }

    // ---------- cgroup file helpers ----------

    /// <summary>Trimmed file content, or null when the file cannot be read.</summary>
    private static string? ReadTrim(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch { return null; }
    }

    /// <summary>
    /// The integer in a cgroup file. "max" and parse failures are reported as null so
    /// callers can render them as unlimited / missing.
    /// </summary>
    private static long? ReadIntFile(string path)
    {
        var s = ReadTrim(path);
        return s != null && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>Parses flat cgroup files such as cpu.stat ("nr_periods 100") into long values.</summary>
    private static Dictionary<string, long>? ReadKVFile(string path)
    {
        var s = ReadTrim(path);
        if (s == null) return null;
        var result = new Dictionary<string, long>();
        foreach (var line in s.Split('\n'))
        {
            var f = Fields(line);
            if (f.Length != 2) continue;
            if (long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                result[f[0]] = n;
        }
        return result;
    }

    private static object? KVOrNull(Dictionary<string, long>? kv, string key) =>
        kv != null && kv.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// The avg10 value of the "some" line of a pressure file
    /// ("some avg10=1.25 avg60=... total=..."), or null when the file is absent.
    /// </summary>
    private static double? ReadPsiAvg10(string path)
    {
        var s = ReadTrim(path);
        if (s == null) return null;
        foreach (var line in s.Split('\n'))
        {
            if (!line.StartsWith("some ", StringComparison.Ordinal)) continue;
            foreach (var tok in Fields(line).Skip(1))
            {
                if (!tok.StartsWith("avg10=", StringComparison.Ordinal)) continue;
                if (double.TryParse(tok.AsSpan("avg10=".Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    return v;
            }
        }
        return null;
    }

    private static string[] Fields(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    // ---------- get_resource_limits ----------

    /// <summary>
    /// Collects the cgroup limits. Never throws: a missing file leaves its field null;
    /// no cgroup at all yields available=false with the reason.
    /// </summary>
    internal static Dictionary<string, object?> CollectResourceLimits()
    {
        var paths = DetectCgroup();
        var warnings = new List<string>();
        var cpu = new Dictionary<string, object?>
        {
            ["quota_cores"] = null, ["quota_us"] = null, ["period_us"] = null, ["shares"] = null,
            ["nr_periods"] = null, ["nr_throttled"] = null, ["throttled_ms"] = null, ["throttle_ratio"] = null,
        };
        var mem = new Dictionary<string, object?>
        {
            ["limit_bytes"] = null, ["usage_bytes"] = null, ["max_usage_bytes"] = null,
            ["usage_percent"] = null, ["oom_kills"] = null,
        };
        var pids = new Dictionary<string, object?> { ["current"] = null, ["limit"] = null };
        var pressure = new Dictionary<string, object?>
        {
            ["cpu_some_avg10"] = null, ["memory_some_avg10"] = null, ["io_some_avg10"] = null,
        };
        // No managed API exposes the open-files rlimit on every supported platform.
        var rlimits = new Dictionary<string, object?> { ["open_files_soft"] = null, ["open_files_hard"] = null };

        var result = new Dictionary<string, object?>
        {
            ["platform"] = PlatformName(),
            ["available"] = paths.Version != "",
            ["cgroup_version"] = null,
            ["cgroup_path"] = null,
            ["cpu"] = cpu,
            ["memory"] = mem,
            ["pids"] = pids,
            ["pressure"] = pressure,
            ["rlimits"] = rlimits,
            ["warnings"] = warnings,
        };
        if (paths.Version == "")
        {
            result["reason"] = "no cgroup found: container limits are only visible inside Linux cgroups (v1 or v2)";
            return result;
        }
        result["cgroup_version"] = paths.Version;
        result["cgroup_path"] = paths.CpuDir;

        // ---- CPU ----
        if (paths.CpuDir != "")
        {
            if (paths.Version == "v2")
            {
                var max = ReadTrim(JoinPath(paths.CpuDir, "cpu.max"));
                if (max != null)
                {
                    var f = Fields(max);
                    if (f.Length == 2)
                    {
                        if (f[0] != "max" && long.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var q))
                            cpu["quota_us"] = q;
                        if (long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var per) && per > 0)
                            cpu["period_us"] = per;
                    }
                }
                var stat = ReadKVFile(JoinPath(paths.CpuDir, "cpu.stat"));
                if (stat != null)
                {
                    cpu["nr_periods"] = KVOrNull(stat, "nr_periods");
                    cpu["nr_throttled"] = KVOrNull(stat, "nr_throttled");
                    if (stat.TryGetValue("throttled_usec", out var t))
                        cpu["throttled_ms"] = Round2(t / 1000.0);
                }
            }
            else
            {
                if (ReadIntFile(JoinPath(paths.CpuDir, "cpu.cfs_quota_us")) is > 0 and long q)
                    cpu["quota_us"] = q;
                if (ReadIntFile(JoinPath(paths.CpuDir, "cpu.cfs_period_us")) is > 0 and long per)
                    cpu["period_us"] = per;
                if (ReadIntFile(JoinPath(paths.CpuDir, "cpu.shares")) is long shares)
                    cpu["shares"] = shares;
                var stat = ReadKVFile(JoinPath(paths.CpuDir, "cpu.stat"));
                if (stat != null)
                {
                    cpu["nr_periods"] = KVOrNull(stat, "nr_periods");
                    cpu["nr_throttled"] = KVOrNull(stat, "nr_throttled");
                    if (stat.TryGetValue("throttled_time", out var t))
                        cpu["throttled_ms"] = Round2(t / 1e6);
                }
            }
            if (cpu["quota_us"] is long quota && cpu["period_us"] is long period && period > 0)
                cpu["quota_cores"] = Round2((double)quota / period);

            if (cpu["nr_periods"] is long n && n > 0 && cpu["nr_throttled"] is long th)
            {
                var ratio = Round2((double)th / n);
                var stalledMs = cpu["throttled_ms"];
                cpu["throttle_ratio"] = ratio;
                if (ratio >= 0.01)
                    warnings.Add(Fmt($"CPU throttled in {ratio * 100:F0}% of periods ({stalledMs} ms stalled so far): the CPU quota is saturated, expect latency spikes"));
            }
        }

        // ---- Memory ----
        if (paths.MemDir != "")
        {
            long? limit = null, usage = null, peak = null;
            if (paths.Version == "v2")
            {
                var max = ReadTrim(JoinPath(paths.MemDir, "memory.max"));
                if (max != null && max != "max"
                    && long.TryParse(max, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v < UnlimitedBytes)
                    limit = v;
                usage = ReadIntFile(JoinPath(paths.MemDir, "memory.current"));
                peak = ReadIntFile(JoinPath(paths.MemDir, "memory.peak")); // absent on older kernels
                var events = ReadKVFile(JoinPath(paths.MemDir, "memory.events"));
                if (events != null)
                    mem["oom_kills"] = KVOrNull(events, "oom_kill");
            }
            else
            {
                if (ReadIntFile(JoinPath(paths.MemDir, "memory.limit_in_bytes")) is long v && v < UnlimitedBytes)
                    limit = v;
                usage = ReadIntFile(JoinPath(paths.MemDir, "memory.usage_in_bytes"));
                peak = ReadIntFile(JoinPath(paths.MemDir, "memory.max_usage_in_bytes"));
                var oom = ReadKVFile(JoinPath(paths.MemDir, "memory.oom_control"));
                if (oom != null)
                    mem["oom_kills"] = KVOrNull(oom, "oom_kill");
            }
            if (limit != null)
            {
                mem["limit_bytes"] = limit;
                if (limit > 0)
                {
                    var used = usage ?? 0;
                    var pct = Round2((double)used / limit.Value * 100);
                    mem["usage_percent"] = pct;
                    if (pct >= 90)
                        warnings.Add(Fmt($"Memory at {pct:F0}% of the cgroup limit ({used} of {limit.Value} bytes)"));
                }
            }
            mem["usage_bytes"] = usage;
            mem["max_usage_bytes"] = peak;
            if (mem["oom_kills"] is long kills && kills > 0)
                warnings.Add($"{kills} OOM kill(s) recorded for this cgroup");
        }

        // ---- PIDs ----
        if (paths.PidsDir != "")
        {
            var current = ReadIntFile(JoinPath(paths.PidsDir, "pids.current"));
            var max = ReadIntFile(JoinPath(paths.PidsDir, "pids.max")); // "max" = unlimited
            pids["current"] = current;
            pids["limit"] = max;
            if (current is long c && max is long l && l > 0 && (double)c / l >= 0.9)
                warnings.Add($"{c} of {l} allowed processes/threads in use");
        }

        // ---- Pressure stall information (v2 only) ----
        if (paths.Version == "v2")
        {
            if (paths.CpuDir != "") pressure["cpu_some_avg10"] = ReadPsiAvg10(JoinPath(paths.CpuDir, "cpu.pressure"));
            if (paths.MemDir != "")
            {
                pressure["memory_some_avg10"] = ReadPsiAvg10(JoinPath(paths.MemDir, "memory.pressure"));
                pressure["io_some_avg10"] = ReadPsiAvg10(JoinPath(paths.MemDir, "io.pressure"));
            }
        }

        return result;
    }

    // ---------- get_tcp_connection_states ----------

    /// <summary>One TCP socket as listed by the OS (addresses as "ip:port"; empty = wildcard).</summary>
    internal sealed record TcpConn(string Local, string Remote, string State);

    internal sealed record RemoteEndpointCount(
        [property: JsonPropertyName("remote_address")] string RemoteAddress,
        [property: JsonPropertyName("count")] int Count);

    /// <summary>Aggregation of <see cref="SummarizeTcp"/>.</summary>
    internal sealed record TcpSummary(
        int Total,
        Dictionary<string, int> ByState,
        List<RemoteEndpointCount> TopRemoteEndpoints,
        List<string> Warnings);

    internal static readonly Dictionary<string, string> TcpStateNames = new()
    {
        ["01"] = "ESTABLISHED", ["02"] = "SYN_SENT", ["03"] = "SYN_RECV", ["04"] = "FIN_WAIT1",
        ["05"] = "FIN_WAIT2", ["06"] = "TIME_WAIT", ["07"] = "CLOSE", ["08"] = "CLOSE_WAIT",
        ["09"] = "LAST_ACK", ["0A"] = "LISTEN", ["0B"] = "CLOSING",
    };

    /// <summary>
    /// Collects the host's TCP socket states. When no source can be read the result
    /// reports available=false with a reason instead of a misleading "0 connections".
    /// </summary>
    internal static Dictionary<string, object?> CollectTcpStates(int limit)
    {
        var (conns, source, reason) = ReadTcpConnections();
        var result = new Dictionary<string, object?>
        {
            ["platform"] = PlatformName(),
            ["available"] = reason == "",
            ["source"] = source,
            ["total"] = conns.Count,
            ["by_state"] = new Dictionary<string, int>(),
            ["top_remote_endpoints"] = new List<RemoteEndpointCount>(),
            ["warnings"] = new List<string>(),
        };
        if (reason != "")
        {
            result["reason"] = reason;
            return result;
        }

        var summary = SummarizeTcp(conns, limit);
        result["total"] = summary.Total;
        result["by_state"] = summary.ByState;
        result["top_remote_endpoints"] = summary.TopRemoteEndpoints;
        result["warnings"] = summary.Warnings;
        return result;
    }

    /// <summary>
    /// Aggregates sockets by state and by remote endpoint (listening sockets excluded)
    /// and derives leak / churn warnings.
    /// </summary>
    internal static TcpSummary SummarizeTcp(IReadOnlyList<TcpConn> conns, int limit)
    {
        var byState = new Dictionary<string, int>();
        var remotes = new Dictionary<string, int>();
        foreach (var c in conns)
        {
            byState[c.State] = byState.GetValueOrDefault(c.State) + 1;
            if (c.State != "LISTEN" && c.Remote != "")
                remotes[c.Remote] = remotes.GetValueOrDefault(c.Remote) + 1;
        }

        // By count descending, then address ascending.
        var top = remotes
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(kv => new RemoteEndpointCount(kv.Key, kv.Value))
            .ToList();

        var warnings = new List<string>();
        if (byState.GetValueOrDefault("CLOSE_WAIT") is var cw && cw >= 50)
            warnings.Add($"{cw} sockets in CLOSE_WAIT: the application is not closing connections (possible leak)");
        if (byState.GetValueOrDefault("TIME_WAIT") is var tw && tw >= 1000)
            warnings.Add($"{tw} sockets in TIME_WAIT: high churn of short-lived connections may exhaust ephemeral ports");
        foreach (var t in top)
        {
            if (t.Count >= 200)
                warnings.Add($"{t.Count} connections to {t.RemoteAddress}");
            break;
        }

        return new TcpSummary(conns.Count, byState, top, warnings);
    }

    /// <summary>
    /// Lists the host's TCP sockets: procfs on Linux, netstat on macOS and Windows.
    /// <c>Reason</c> is non-empty when no source could be read.
    /// </summary>
    internal static (List<TcpConn> Conns, string Source, string Reason) ReadTcpConnections() =>
        Platform == "linux"
            ? ReadProcNetTcp(ProcNetTcpPaths)
            // As in Go, where the command exists only on macOS and Windows.
            : (Platform == "darwin" || Platform == "windows") && NetstatCommand is { Length: > 0 } command
                ? ReadNetstat(command, NetstatTimeoutMs)
                : (new List<TcpConn>(), "", "TCP connection states are only available on Linux, macOS and Windows");

    /// <summary>Reads /proc/net/tcp and tcp6; no socket at all is reported as a reason, not as "0 connections".</summary>
    internal static (List<TcpConn> Conns, string Source, string Reason) ReadProcNetTcp(IReadOnlyList<string> paths)
    {
        var conns = new List<TcpConn>();
        foreach (var p in paths)
            conns.AddRange(ParseProcNetTcp(p));
        return conns.Count > 0
            ? (conns, "procfs", "")
            : (conns, "procfs", "no TCP sockets found in procfs");
    }

    /// <summary>Runs the fixed netstat command and parses its output.</summary>
    internal static (List<TcpConn> Conns, string Source, string Reason) ReadNetstat(string[] command, int timeoutMs)
    {
        var (output, failure) = RunCommand(command, timeoutMs);
        if (output == null)
            return (new List<TcpConn>(), "netstat", $"netstat failed: {failure}");

        // Honest "unknown" rather than a misleading "no connections": sandboxes and some
        // macOS setups hide the TCP table from netstat.
        var parsed = ParseNetstat(output);
        return parsed.Count > 0
            ? (parsed, "netstat", "")
            : (new List<TcpConn>(), "netstat", "netstat returned no TCP sockets (the TCP table may be hidden by a sandbox or OS policy)");
    }

    /// <summary>
    /// Runs a fixed command with the given timeout and captures its stdout. No tool
    /// parameter ever reaches the command line.
    /// </summary>
    private static (string? Output, string? Failure) RunCommand(string[] command, int timeoutMs)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = command[0],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in command.Skip(1))
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo);
            if (process == null)
                return (null, "process could not be started");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ToolExecutionContext.CurrentToken, timeoutCts.Token);
            try
            {
                process.WaitForExitAsync(linkedCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                _ = stdout.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = stderr.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return (null, timeoutCts.IsCancellationRequested ? $"timed out after {timeoutMs} ms" : "cancelled");
            }
            if (!stdout.Wait(500) || !stderr.Wait(500))
                return (null, $"timed out after {timeoutMs} ms");
            return (stdout.Result, stderr.Result);
        }
        catch (Exception e)
        {
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Parses /proc/net/tcp (and tcp6): hex little-endian addresses and two-digit hex
    /// state codes. Unreadable files yield no sockets.
    /// </summary>
    internal static List<TcpConn> ParseProcNetTcp(string path)
    {
        var result = new List<TcpConn>();
        string data;
        try { data = File.ReadAllText(path); }
        catch { return result; }

        var lines = data.Split('\n');
        for (var i = 1; i < lines.Length; i++) // skip the header
        {
            var f = Fields(lines[i]);
            if (f.Length < 4) continue;
            var (localIp, localPort, localOk) = ParseProcAddr(f[1]);
            var (remoteIp, remotePort, remoteOk) = ParseProcAddr(f[2]);
            if (!localOk || !remoteOk) continue;
            result.Add(new TcpConn(
                JoinHostPort(localIp, localPort),
                JoinHostPort(remoteIp, remotePort),
                TcpStateNames.GetValueOrDefault(f[3], "")));
        }
        return result;
    }

    /// <summary>
    /// Decodes "0100007F:0BB8" (IPv4) or 32 hex chars (IPv6) into IP and port strings;
    /// procfs stores each 32-bit word in little-endian order.
    /// </summary>
    internal static (string Ip, string Port, bool Ok) ParseProcAddr(string s)
    {
        var i = s.LastIndexOf(':');
        if (i < 0) return ("", "", false);

        byte[] raw;
        try { raw = Convert.FromHexString(s[..i]); }
        catch (FormatException) { return ("", "", false); }
        if (raw.Length != 4 && raw.Length != 16) return ("", "", false);

        var b = new byte[raw.Length];
        for (var w = 0; w < raw.Length; w += 4)
            for (var k = 0; k < 4; k++)
                b[w + k] = raw[w + 3 - k];

        if (!long.TryParse(s[(i + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port))
            return ("", "", false);

        // IPv4-mapped IPv6 addresses (::ffff:a.b.c.d) are printed as plain IPv4, as Go does.
        var v4Mapped = b.Length == 16 && b.AsSpan(0, 10).IndexOfAnyExcept((byte)0) < 0 && b[10] == 0xFF && b[11] == 0xFF;
        var ip = v4Mapped
            ? new IPAddress(b.AsSpan(12, 4)).ToString()
            : new IPAddress(b).ToString();
        return (ip, port.ToString(CultureInfo.InvariantCulture), true);
    }

    private static string JoinHostPort(string ip, string port) => ip.Contains(':') ? $"[{ip}]:{port}" : $"{ip}:{port}";

    /// <summary>
    /// Parses `netstat -an -p tcp` output:
    ///
    /// macOS:   "tcp4  0  0  127.0.0.1.5432  127.0.0.1.52341  ESTABLISHED"
    /// Windows: "TCP  127.0.0.1:5432  127.0.0.1:52341  ESTABLISHED"
    /// </summary>
    internal static List<TcpConn> ParseNetstat(string output)
    {
        var conns = new List<TcpConn>();
        foreach (var line in output.Split('\n'))
        {
            var f = Fields(line);
            if (f.Length < 4) continue;
            var proto = f[0];
            var isTcp = string.Equals(proto, "tcp", StringComparison.OrdinalIgnoreCase)
                || (f.Length >= 6 && string.Equals(proto.TrimEnd('4', '6'), "tcp", StringComparison.OrdinalIgnoreCase));
            if (!isTcp) continue;

            int local, remote, state;
            if (f.Length >= 6)
            {
                local = 3; remote = 4; state = 5; // macOS layout (tcp4/tcp6, recv-q, send-q)
            }
            else
            {
                local = 1; remote = 2; state = 3; // Windows layout
            }
            conns.Add(new TcpConn(
                NormalizeNetstatAddr(f[local]),
                NormalizeNetstatAddr(f[remote]),
                f[state].ToUpperInvariant()));
        }
        return conns;
    }

    private static bool IsDigits(string s) => s.Length > 0 && s.All(char.IsDigit);

    /// <summary>
    /// Turns "127.0.0.1.5432" / "::1.5432" into "ip:port" and wildcard endpoints
    /// ("*.*", "*.3000") into "".
    /// </summary>
    internal static string NormalizeNetstatAddr(string s)
    {
        if (s == "" || s.StartsWith('*')) return "";
        var i = s.LastIndexOf(':');
        if (i > 0)
        {
            if (s[i - 1] == ']') return s; // Windows "[::1]:port"
            if (!s.AsSpan(0, i).Contains(':') && IsDigits(s[(i + 1)..])) return s; // Windows "127.0.0.1:port"
        }
        var j = s.LastIndexOf('.');
        if (j > 0) return s[..j] + ":" + s[(j + 1)..];
        return s;
    }
}
