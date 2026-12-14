using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace DebugAgents;

/// <summary>Which profiling tool holds the process's single EventPipe session.</summary>
internal enum ProfilerKind
{
    None = 0,
    Cpu = 1,
    Allocation = 2,
}

/// <summary>
/// The rule that only one EventPipe sampling session runs at a time, shared by <c>start_cpu_profile</c> and
/// <c>get_alloc_profile</c>; the tool that does not hold it says which one does.
/// </summary>
internal static class ProfilerGate
{
    private static int _holder; // (int)ProfilerKind

    internal static ProfilerKind Current => (ProfilerKind)Volatile.Read(ref _holder);

    internal static string? OwnerName => Current switch
    {
        ProfilerKind.Cpu => "start_cpu_profile",
        ProfilerKind.Allocation => "get_alloc_profile",
        _ => null,
    };

    internal static bool TryAcquire(ProfilerKind kind) =>
        Interlocked.CompareExchange(ref _holder, (int)kind, (int)ProfilerKind.None) == (int)ProfilerKind.None;

    internal static void Release(ProfilerKind kind) =>
        Interlocked.CompareExchange(ref _holder, (int)ProfilerKind.None, (int)kind);
}

/// <summary>One provider enabled in an EventPipe session.</summary>
internal sealed record EventPipeProvider(string Name, ulong Keywords, uint Level, string FilterData = "");

/// <summary>
/// A self-attached EventPipe tracing session over the .NET runtime's diagnostic IPC (DOTNET_IPC_V1):
/// starts <c>CollectTracing2</c> with the given providers (NetTrace format, rundown requested), drains the
/// trace stream in the background into a bounded buffer, and stops the session on <see cref="StopAndCollect"/>.
/// Parsing is left to the caller (see <see cref="EventPipeCpuSampler.NetTraceParser"/>).
/// </summary>
internal sealed class EventPipeTraceSession : IDisposable
{
    private const byte EventPipeCommandSet = 0x02;
    private const byte StopTracingCommandId = 0x01;
    private const byte CollectTracing2CommandId = 0x03;
    private const byte ResponseCommandSet = 0xFF;
    private const byte ResponseOk = 0x00;
    private const int MaxTraceBytes = 64 * 1024 * 1024;

    private static int _activeSessions;

    /// <summary>Sessions that were started and not yet stopped (a test checks that it is back at 0).</summary>
    internal static int ActiveSessionCount => Volatile.Read(ref _activeSessions);

    private readonly string _endpoint;
    private readonly bool _isNamedPipe;
    private readonly Stream _traceStream;
    private readonly ulong _sessionId;
    // The trace is kept in 64 KB blocks (below the large-object-heap threshold) so that buffering it does not
    // itself produce large allocations the allocation profiler would attribute to the sampler.
    private const int BlockSize = 64 * 1024;
    private readonly List<(byte[] Block, int Length)> _blocks = new();
    private long _bufferedBytes;
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerTask;
    private int _stopped;
    private bool _overflowed;
    private int _disposed;

    /// <summary>True when the in-process buffer hit its cap and the tail of the trace was dropped.</summary>
    internal bool Truncated => _overflowed;

    private EventPipeTraceSession(string endpoint, bool isNamedPipe, Stream traceStream, ulong sessionId)
    {
        _endpoint = endpoint;
        _isNamedPipe = isNamedPipe;
        _traceStream = traceStream;
        _sessionId = sessionId;
        Interlocked.Increment(ref _activeSessions);
        _readerTask = Task.Run(ReadLoopAsync);
    }

    /// <summary>DOTNET_EnableDiagnostics=0 (or the COMPlus_ spelling) switched the runtime's diagnostics IPC off.</summary>
    internal static bool IsDiagnosticsDisabledByEnv()
    {
        var v = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics")
            ?? Environment.GetEnvironmentVariable("COMPlus_EnableDiagnostics");
        return string.Equals(v?.Trim(), "0", StringComparison.Ordinal);
    }

    public static bool TryStart(IReadOnlyList<EventPipeProvider> providers, out EventPipeTraceSession? session, out string? unavailableReason)
    {
        session = null;
        unavailableReason = null;

        if (IsDiagnosticsDisabledByEnv())
        {
            unavailableReason = "DOTNET_EnableDiagnostics is disabled (0); EventPipe diagnostic IPC is unavailable.";
            return false;
        }

        if (!TryLocateSelfIpcEndpoint(out var endpoint, out var isNamedPipe))
        {
            unavailableReason = "Diagnostics IPC endpoint not found (DOTNET_EnableDiagnostics may be 0).";
            return false;
        }

        Stream? stream = null;
        try
        {
            stream = Connect(endpoint, isNamedPipe, timeoutMs: 1000);
            var req = BuildCollectTracing2Request(providers);
            stream.Write(req, 0, req.Length);
            stream.Flush();

            var hdr = ReadExact(stream, 20);
            var respSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14, 2));
            var cmdSet = hdr[16];
            var cmdId = hdr[17];
            var bodyLen = Math.Max(0, respSize - 20);
            var body = bodyLen > 0 ? ReadExact(stream, bodyLen) : Array.Empty<byte>();

            if (cmdSet != ResponseCommandSet || cmdId != ResponseOk || body.Length < 8)
            {
                var hr = body.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(body) : 0u;
                unavailableReason = $"EventPipe CollectTracing2 rejected (cmdId=0x{cmdId:X2}, hr=0x{hr:X8}).";
                stream.Dispose();
                return false;
            }

            var sessionId = BinaryPrimitives.ReadUInt64LittleEndian(body);
            if (sessionId == 0)
            {
                unavailableReason = "EventPipe CollectTracing2 returned session id 0.";
                stream.Dispose();
                return false;
            }

            session = new EventPipeTraceSession(endpoint, isNamedPipe, stream, sessionId);
            return true;
        }
        catch (Exception ex)
        {
            stream?.Dispose();
            unavailableReason = $"EventPipe self-attach failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Stops the session (rundown flushes method symbols), waits for the trace stream to end and returns the
    /// trace as a buffer rented from <see cref="ArrayPool{Byte}.Shared" (the first <c>Length</c> bytes are the
    /// trace; return it with <see cref="ReturnTrace"/> after parsing). Always disposes the session.
    /// </summary>
    internal (byte[] Bytes, int Length, bool Truncated) StopAndCollect(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return (Array.Empty<byte>(), 0, _overflowed);

        (byte[] Bytes, int Length, bool Truncated)? collected = null;
        try
        {
            try
            {
                SendStopTracing(_endpoint, _isNamedPipe, _sessionId);
            }
            catch
            {
                // If StopTracing failed, cancel the reader so we do not hang.
                _readerCts.Cancel();
            }

            // Observe caller cancellation/timeout while still guaranteeing Dispose() in finally.
            using var reg = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => _readerCts.Cancel())
                : default;
            if (!_readerTask.Wait(TimeSpan.FromSeconds(5)))
            {
                _readerCts.Cancel();
                try { _traceStream.Dispose(); } catch { }
                try { _readerTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            }

            // The blocks are handed to the caller before Dispose() returns whatever is left to the pool.
            collected = Assemble();
        }
        catch
        {
            // Ignore read loop cancellation exceptions.
        }
        finally
        {
            Dispose();
        }

        return collected ?? (Array.Empty<byte>(), 0, _overflowed);
    }

    private (byte[] Bytes, int Length, bool Truncated) Assemble()
    {
        lock (_blocks)
        {
            var length = (int)Math.Min(_bufferedBytes, int.MaxValue);
            var bytes = length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(length);
            int offset = 0;
            foreach (var (block, blockLength) in _blocks)
            {
                if (offset < length)
                    Buffer.BlockCopy(block, 0, bytes, offset, Math.Min(blockLength, length - offset));
                offset += blockLength;
                ArrayPool<byte>.Shared.Return(block);
            }

            var truncated = _overflowed;
            _blocks.Clear();
            _bufferedBytes = 0;
            return (bytes, length, truncated);
        }
    }

    /// <summary>Returns a trace buffer obtained from <see cref="StopAndCollect"/> to the pool.</summary>
    internal static void ReturnTrace(byte[] buffer)
    {
        if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _readerCts.Cancel(); } catch { }
        try { _traceStream.Dispose(); } catch { }
        try { _readerCts.Dispose(); } catch { }
        lock (_blocks)
        {
            foreach (var (block, _) in _blocks) ArrayPool<byte>.Shared.Return(block);
            _blocks.Clear();
            _bufferedBytes = 0;
        }
        Interlocked.Decrement(ref _activeSessions);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_readerCts.IsCancellationRequested)
            {
                var block = ArrayPool<byte>.Shared.Rent(BlockSize);
                int read;
                try
                {
                    read = await _traceStream.ReadAsync(block, 0, BlockSize, _readerCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(block);
                    throw;
                }
                if (read <= 0)
                {
                    ArrayPool<byte>.Shared.Return(block);
                    break;
                }
                lock (_blocks)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        ArrayPool<byte>.Shared.Return(block);
                        break;
                    }
                    if (_bufferedBytes + read <= MaxTraceBytes)
                    {
                        _blocks.Add((block, read));
                        _bufferedBytes += read;
                    }
                    else
                    {
                        _overflowed = true;
                        ArrayPool<byte>.Shared.Return(block);
                    }
                }
            }
        }
        catch
        {
            // Stream closed or cancelled on shutdown.
        }
    }

    private static void SendStopTracing(string endpoint, bool isNamedPipe, ulong sessionId)
    {
        using var stopStream = Connect(endpoint, isNamedPipe, timeoutMs: 1500);
        var req = new byte[28];
        Encoding.ASCII.GetBytes("DOTNET_IPC_V1\0", req.AsSpan(0, 14));
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(14, 2), 28);
        req[16] = EventPipeCommandSet;
        req[17] = StopTracingCommandId;
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(18, 2), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(20, 8), sessionId);
        stopStream.Write(req, 0, req.Length);
        stopStream.Flush();
        // Drain the 20-byte header + response body so the runtime completes stop cleanly.
        var hdr = ReadExact(stopStream, 20);
        var respSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14, 2));
        if (respSize > 20)
            _ = ReadExact(stopStream, respSize - 20);
    }

    private static bool TryLocateSelfIpcEndpoint(out string endpoint, out bool isNamedPipe)
    {
        var pid = Environment.ProcessId;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            endpoint = $"dotnet-diagnostic-{pid}";
            isNamedPipe = true;
            return true;
        }

        isNamedPipe = false;
        var dirs = new List<string>();
        var tmpDir = Environment.GetEnvironmentVariable("TMPDIR");
        if (!string.IsNullOrEmpty(tmpDir)) dirs.Add(tmpDir);
        dirs.Add(Path.GetTempPath());
        dirs.Add("/tmp");

        foreach (var dir in dirs.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var match = Directory.GetFiles(dir, $"dotnet-diagnostic-{pid}-*-socket")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (match != null)
                {
                    endpoint = match;
                    return true;
                }
            }
            catch
            {
                // Ignore unreadable directories.
            }
        }

        endpoint = "";
        return false;
    }

    private static Stream Connect(string endpoint, bool isNamedPipe, int timeoutMs)
    {
        if (isNamedPipe)
        {
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);
            return pipe;
        }

        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            sock.Connect(new UnixDomainSocketEndPoint(endpoint));
            return new NetworkStream(sock, ownsSocket: true);
        }
        catch
        {
            sock.Dispose();
            throw;
        }
    }

    private static byte[] BuildCollectTracing2Request(IReadOnlyList<EventPipeProvider> providers)
    {
        using var payload = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf8 = stackalloc byte[8];

        // CircularBufferMB (16 MB), Format = NetTrace (1), RequestRundown = true (1), ProviderCount.
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 16);
        payload.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 1);
        payload.Write(buf4);
        payload.WriteByte(1); // requestRundown = true (emits MethodDCStopVerbose symbols at stop)
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, (uint)providers.Count);
        payload.Write(buf4);

        foreach (var provider in providers)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf8, provider.Keywords);
            payload.Write(buf8);
            BinaryPrimitives.WriteUInt32LittleEndian(buf4, provider.Level);
            payload.Write(buf4);
            WriteIpcString(payload, provider.Name);
            WriteIpcString(payload, provider.FilterData);
        }

        var pBytes = payload.ToArray();
        var totalSize = (ushort)(20 + pBytes.Length);
        var req = new byte[totalSize];
        Encoding.ASCII.GetBytes("DOTNET_IPC_V1\0", req.AsSpan(0, 14));
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(14, 2), totalSize);
        req[16] = EventPipeCommandSet;
        req[17] = CollectTracing2CommandId;
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(18, 2), 0);
        Buffer.BlockCopy(pBytes, 0, req, 20, pBytes.Length);
        return req;
    }

    private static void WriteIpcString(Stream s, string value)
    {
        Span<byte> len = stackalloc byte[4];
        if (string.IsNullOrEmpty(value))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(len, 0);
            s.Write(len);
            return;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)(value.Length + 1));
        s.Write(len);
        var bytes = Encoding.Unicode.GetBytes(value + "\0");
        s.Write(bytes, 0, bytes.Length);
    }

    private static byte[] ReadExact(Stream s, int count)
    {
        var buf = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = s.Read(buf, offset, count - offset);
            if (n <= 0) throw new EndOfStreamException($"IPC stream ended after {offset}/{count} bytes.");
            offset += n;
        }
        return buf;
    }
}
