using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DebugAgents;

/// <summary>
/// System information in one answer (the tool the other ports call <c>get_system_info</c>): host, operating
/// system, CPU, memory and load average. The .NET-specific process figures stay in <c>get_process_info</c>,
/// <c>get_runtime_info</c>, <c>get_deployment_info</c> and <c>get_disk_usage</c>; nothing here repeats them
/// beyond what the common shape needs. A figure the platform does not give is null, and <c>dotnet</c> says why.
/// </summary>
public static class SystemInfoInspector
{
    [DebugTool("get_system_info",
        "Host, operating system, CPU, memory and load average in one answer: hostname, os, arch, cpu_count, cpu_model, "
        + "total_memory_gb, free_memory_gb, load_average (null on Windows), system_uptime. Process, runtime and disk "
        + "figures are in get_process_info, get_runtime_info and get_disk_usage.")]
    public static object GetSystemInfo()
    {
        double? totalGb = null, freeGb = null;
        string? memoryNote = null;
        try
        {
            (totalGb, freeGb, memoryNote) = NativeSystemInfo.ReadMemory();
        }
        catch (Exception ex)
        {
            memoryNote = $"memory figures unavailable: {ex.Message}";
        }

        double[]? load = null;
        string? loadNote = null;
        try
        {
            (load, loadNote) = NativeSystemInfo.ReadLoadAverage();
        }
        catch (Exception ex)
        {
            loadNote = $"load average unavailable: {ex.Message}";
        }

        double? systemUptime = null;
        try
        {
            systemUptime = NativeSystemInfo.ReadSystemUptimeSeconds();
        }
        catch
        {
            // null below, with the reason in dotnet.note
        }

        string? cpuModel = null;
        try
        {
            cpuModel = NativeSystemInfo.ReadCpuModel();
        }
        catch
        {
            // null below
        }

        string os;
        try { os = RuntimeInformation.OSDescription.Trim(); }
        catch { os = "Unknown"; }

        string hostname;
        try { hostname = Environment.MachineName; }
        catch { hostname = "Unknown"; }

        double processUptime;
        try
        {
            using var process = Process.GetCurrentProcess();
            processUptime = Math.Round((DateTime.Now - process.StartTime).TotalSeconds);
        }
        catch
        {
            processUptime = -1;
        }

        var notes = new List<string>();
        if (totalGb == null) notes.Add(memoryNote ?? "total and free memory are not available on this platform.");
        else if (memoryNote != null) notes.Add(memoryNote);
        if (load == null) notes.Add(loadNote ?? "load average is not available on this platform (Windows has none).");
        if (cpuModel == null) notes.Add("cpu_model is not exposed by this platform.");
        if (systemUptime == null) notes.Add("system uptime is not available on this platform.");

        return new Dictionary<string, object?>
        {
            ["hostname"] = hostname,
            ["os"] = os,
            ["arch"] = RuntimeInformation.OSArchitecture.ToString(),
            ["cpu_count"] = Environment.ProcessorCount,
            ["cpu_model"] = cpuModel,
            ["total_memory_gb"] = totalGb,
            ["free_memory_gb"] = freeGb,
            ["load_average"] = load,
            ["system_uptime"] = systemUptime,
            ["process_uptime_seconds"] = processUptime >= 0 ? processUptime : null,
            ["message"] = notes.Count == 0 ? null : string.Join(" ", notes),
            ["dotnet"] = new Dictionary<string, object?>
            {
                ["runtime_version"] = Environment.Version.ToString(),
                ["framework_description"] = RuntimeInformation.FrameworkDescription,
                ["os_description"] = RuntimeInformation.OSDescription,
                ["process_architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
                ["processor_count"] = Environment.ProcessorCount,
                ["memory_source"] = NativeSystemInfo.MemorySource,
                ["load_average_source"] = NativeSystemInfo.LoadAverageSource,
                ["uptime_source"] = NativeSystemInfo.UptimeSource,
                ["note"] = notes.Count == 0 ? null : string.Join(" ", notes),
            },
        };
    }
}

/// <summary>
/// The few system figures the BCL does not expose: physical memory, load average, system uptime and the CPU
/// model, read from procfs (Linux), sysctl/libc (macOS) and GlobalMemoryStatusEx (Windows). Every read
/// answers null where the platform has no such figure; nothing is estimated.
/// </summary>
internal static class NativeSystemInfo
{
    private const string ProcMeminfo = "/proc/meminfo";
    private const string ProcLoadavg = "/proc/loadavg";
    private const string ProcUptime = "/proc/uptime";
    private const string ProcCpuinfo = "/proc/cpuinfo";

    public static string MemorySource { get; private set; } = "unavailable";
    public static string LoadAverageSource { get; private set; } = "unavailable";
    public static string UptimeSource { get; private set; } = "unavailable";

    internal static (double? TotalGb, double? FreeGb, string? Note) ReadMemory()
    {
        if (File.Exists(ProcMeminfo))
        {
            MemorySource = "procfs:/proc/meminfo";
            double? total = null, available = null;
            foreach (var line in File.ReadLines(ProcMeminfo))
            {
                var sep = line.IndexOf(':');
                if (sep <= 0) continue;
                var name = line[..sep];
                var rest = line[(sep + 1)..].Trim().Split(' ');
                if (rest.Length == 0 || !long.TryParse(rest[0], out var kb)) continue;
                if (name == "MemTotal") total = kb / 1024.0 / 1024.0;
                else if (name == "MemAvailable") available = kb / 1024.0 / 1024.0;
                if (total != null && available != null) break;
            }
            return (Round(total), Round(available), null);
        }

        if (OperatingSystem.IsMacOS())
        {
            MemorySource = "sysctl:hw.memsize";
            var total = SysctlUInt64("hw.memsize");
            // Free memory needs Mach's vm_statistics, which the BCL does not expose; the managed heap is in get_memory_stats.
            return (total == null ? null : Round(total.Value / 1024.0 / 1024.0 / 1024.0), null,
                "free_memory_gb is not read on macOS (the BCL exposes no free-memory figure); the managed heap is in get_memory_stats.");
        }

        if (OperatingSystem.IsWindows())
        {
            MemorySource = "GlobalMemoryStatusEx";
            var status = new MemoryStatusEx { DwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                return (Round(status.UllTotalPhys / 1024.0 / 1024.0 / 1024.0), Round(status.UllAvailPhys / 1024.0 / 1024.0 / 1024.0), null);
            }
            return (null, null, "GlobalMemoryStatusEx failed.");
        }

        return (null, null, "physical memory is not read on this platform.");
    }

    internal static (double[]? Load, string? Note) ReadLoadAverage()
    {
        if (File.Exists(ProcLoadavg))
        {
            LoadAverageSource = "procfs:/proc/loadavg";
            var parts = File.ReadAllText(ProcLoadavg).Trim().Split(' ');
            if (parts.Length >= 3 && Try(parts[0], out var a) && Try(parts[1], out var b) && Try(parts[2], out var c))
                return (new[] { a, b, c }, null);
            return (null, "/proc/loadavg did not parse.");
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            LoadAverageSource = "libc:getloadavg";
            var values = new double[3];
            var got = getloadavg(values, 3);
            if (got >= 1) return (values.Take(got).ToArray(), null);
            return (null, "getloadavg returned nothing.");
        }

        return (null, "this platform has no load average.");
    }

    internal static double? ReadSystemUptimeSeconds()
    {
        if (File.Exists(ProcUptime))
        {
            UptimeSource = "procfs:/proc/uptime";
            var first = File.ReadAllText(ProcUptime).Trim().Split(' ')[0];
            return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? Math.Round(seconds) : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            UptimeSource = "sysctl:kern.boottime";
            var boot = SysctlBootTime();
            return boot == null ? null : Math.Round((DateTimeOffset.UtcNow - boot.Value).TotalSeconds);
        }

        if (OperatingSystem.IsWindows())
        {
            UptimeSource = "GetTickCount64";
            return Math.Round(GetTickCount64() / 1000.0);
        }

        return null;
    }

    internal static string? ReadCpuModel()
    {
        if (File.Exists(ProcCpuinfo))
        {
            foreach (var line in File.ReadLines(ProcCpuinfo))
            {
                var sep = line.IndexOf(':');
                if (sep <= 0) continue;
                if (line[..sep].Trim() == "model name")
                {
                    var model = line[(sep + 1)..].Trim();
                    if (model.Length > 0) return model;
                }
            }
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            var brand = SysctlString("machdep.cpu.brand_string");
            if (!string.IsNullOrWhiteSpace(brand)) return brand;
            var cpu = SysctlString("hw.target");
            return string.IsNullOrWhiteSpace(cpu) ? null : cpu;
        }

        // Windows: the processor name lives in the registry (HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0);
        // reading it needs Microsoft.Win32.Registry, which the library does not reference on purpose.
        return null;
    }

    private static double? Round(double? gb) => gb == null ? null : Math.Round(gb.Value, 2);

    private static bool Try(string s, out double value) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong UllTotalPhys;
        public ulong UllAvailPhys;
        public ulong UllTotalPageFile;
        public ulong UllAvailPageFile;
        public ulong UllTotalVirtual;
        public ulong UllAvailVirtual;
        public ulong UllAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    [DllImport("libc")]
    private static extern int getloadavg(double[] loadavg, int nelem);

    [DllImport("libc")]
    private static extern int sysctlbyname([MarshalAs(UnmanagedType.LPStr)] string name, out ulong oldValue, ref nuint oldLen, IntPtr newValue, nuint newLen);

    [DllImport("libc")]
    private static extern int sysctlbyname([MarshalAs(UnmanagedType.LPStr)] string name, IntPtr oldValue, ref nuint oldLen, IntPtr newValue, nuint newLen);

    private static ulong? SysctlUInt64(string name)
    {
        nuint len = (nuint)sizeof(ulong);
        return sysctlbyname(name, out var value, ref len, IntPtr.Zero, 0) == 0 ? value : null;
    }

    private static string? SysctlString(string name)
    {
        nuint len = 0;
        if (sysctlbyname(name, IntPtr.Zero, ref len, IntPtr.Zero, 0) != 0 || len == 0) return null;
        var buffer = Marshal.AllocHGlobal((nint)len);
        try
        {
            if (sysctlbyname(name, buffer, ref len, IntPtr.Zero, 0) != 0) return null;
            return Marshal.PtrToStringAnsi(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // kern.boottime is a timeval; its seconds part is the boot time.
    private static DateTimeOffset? SysctlBootTime()
    {
        nuint len = 16;
        var buffer = Marshal.AllocHGlobal(16);
        try
        {
            if (sysctlbyname("kern.boottime", buffer, ref len, IntPtr.Zero, 0) != 0) return null;
            var seconds = Marshal.ReadInt64(buffer);
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
