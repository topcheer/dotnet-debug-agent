using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace DebugAgents;

internal sealed record NetTraceSampleResult(
    int TotalSamples,
    int ManagedSamples,
    int ExternalSamples,
    int SampledThreads,
    List<FunctionProfile> Functions,
    string? DiagnosticNote,
    string? Error = null);

/// <summary>
/// Self-attached EventPipe CPU sampler speaking the .NET Diagnostics IPC protocol
/// (DOTNET_IPC_V1) directly to this process's runtime diagnostic server. Captures
/// Microsoft-DotNETCore-SampleProfiler stacks across every managed thread and parses the
/// resulting NetTrace v4 stream with rundown method symbols — zero external NuGet packages.
/// </summary>
internal sealed class EventPipeCpuSampler : IDisposable
{
    private const byte EventPipeCommandSet = 0x02;
    private const byte StopTracingCommandId = 0x01;
    private const byte CollectTracing2CommandId = 0x03;
    private const byte ResponseCommandSet = 0xFF;
    private const byte ResponseOk = 0x00;
    private const int MaxTraceBytes = 64 * 1024 * 1024;
    private const int SamplePeriodMs = 1; // Microsoft-DotNETCore-SampleProfiler ticks every ~1 ms.

    private readonly string _endpoint;
    private readonly bool _isNamedPipe;
    private readonly Stream _traceStream;
    private readonly ulong _sessionId;
    private readonly MemoryStream _buffer = new();
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerTask;
    private int _stopped;
    private bool _overflowed;

    private EventPipeCpuSampler(string endpoint, bool isNamedPipe, Stream traceStream, ulong sessionId)
    {
        _endpoint = endpoint;
        _isNamedPipe = isNamedPipe;
        _traceStream = traceStream;
        _sessionId = sessionId;
        _readerTask = Task.Run(ReadLoopAsync);
    }

    public static bool TryStart(out EventPipeCpuSampler? sampler, out string? unavailableReason)
    {
        sampler = null;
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
            var req = BuildCollectTracing2Request();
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

            sampler = new EventPipeCpuSampler(endpoint, isNamedPipe, stream, sessionId);
            return true;
        }
        catch (Exception ex)
        {
            stream?.Dispose();
            unavailableReason = $"EventPipe self-attach failed: {ex.Message}";
            return false;
        }
    }

    public NetTraceSampleResult StopAndParse(TimeSpan elapsed, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(), null);

        try
        {
            try
            {
                SendStopTracing();
            }
            catch
            {
                // If StopTracing failed, cancel the reader so we do not hang.
                _readerCts.Cancel();
            }

            // Rundown flushes method symbols and closes the trace stream cleanly.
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
        }
        catch
        {
            // Ignore read loop cancellation exceptions.
        }
        finally
        {
            Dispose();
        }

        byte[] bytes;
        lock (_buffer)
        {
            bytes = _buffer.ToArray();
            _buffer.SetLength(0);
            _buffer.Capacity = 0;
        }

        if (bytes.Length == 0)
        {
            return new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(),
                "EventPipe stream produced no trace bytes.",
                Error: "EventPipe stream produced no trace bytes.");
        }

        try
        {
            return NetTraceParser.Parse(bytes, elapsed, _overflowed);
        }
        catch (Exception ex)
        {
            var err = $"NetTrace parse failed: {ex.Message}";
            return new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(), err, Error: err);
        }
    }

    public void Dispose()
    {
        try { _readerCts.Cancel(); } catch { }
        try { _traceStream.Dispose(); } catch { }
        try { _readerCts.Dispose(); } catch { }
    }

    private async Task ReadLoopAsync()
    {
        var chunk = new byte[65536];
        try
        {
            while (!_readerCts.IsCancellationRequested)
            {
                int read = await _traceStream.ReadAsync(chunk, 0, chunk.Length, _readerCts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                lock (_buffer)
                {
                    if (_buffer.Length + read <= MaxTraceBytes)
                        _buffer.Write(chunk, 0, read);
                    else
                        _overflowed = true;
                }
            }
        }
        catch
        {
            // Stream closed or cancelled on shutdown.
        }
    }

    private void SendStopTracing()
    {
        using var stopStream = Connect(_endpoint, _isNamedPipe, timeoutMs: 1500);
        var req = new byte[28];
        Encoding.ASCII.GetBytes("DOTNET_IPC_V1\0", req.AsSpan(0, 14));
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(14, 2), 28);
        req[16] = EventPipeCommandSet;
        req[17] = StopTracingCommandId;
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(18, 2), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(req.AsSpan(20, 8), _sessionId);
        stopStream.Write(req, 0, req.Length);
        stopStream.Flush();
        // Drain the 20-byte header + response body so the runtime completes stop cleanly.
        var hdr = ReadExact(stopStream, 20);
        var respSize = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(14, 2));
        if (respSize > 20)
            _ = ReadExact(stopStream, respSize - 20);
    }

    private static bool IsDiagnosticsDisabledByEnv()
    {
        var v = Environment.GetEnvironmentVariable("DOTNET_EnableDiagnostics")
            ?? Environment.GetEnvironmentVariable("COMPlus_EnableDiagnostics");
        return string.Equals(v?.Trim(), "0", StringComparison.Ordinal);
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

    private static byte[] BuildCollectTracing2Request()
    {
        using var payload = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf8 = stackalloc byte[8];

        // CircularBufferMB (16 MB), Format = NetTrace (1), RequestRundown = true (1), ProviderCount = 1.
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 16);
        payload.Write(buf4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 1);
        payload.Write(buf4);
        payload.WriteByte(1); // requestRundown = true (emits MethodDCStopVerbose symbols at stop)
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 1);
        payload.Write(buf4);

        // Provider: Microsoft-DotNETCore-SampleProfiler, keywords=0, logLevel=Informational(4), filterData="".
        BinaryPrimitives.WriteUInt64LittleEndian(buf8, 0);
        payload.Write(buf8);
        BinaryPrimitives.WriteUInt32LittleEndian(buf4, 4);
        payload.Write(buf4);
        WriteIpcString(payload, "Microsoft-DotNETCore-SampleProfiler");
        WriteIpcString(payload, "");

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

    /// <summary>
    /// Minimal NetTrace v4 (FastSerialization) reader for SampleProfiler stacks and
    /// DotNETRuntimeRundown MethodDCStopVerbose / MethodLoadVerbose symbol records.
    /// </summary>
    internal static class NetTraceParser
    {
        private readonly record struct MetadataInfo(string Provider, uint EventId);
        private readonly record struct MethodRange(ulong Start, ulong End, string ClassName, string MethodName, string FullName);

        private const uint SupportedNetTraceVersion = 4;

        private static NetTraceSampleResult ParseError(string message) =>
            new(0, 0, 0, 0, new List<FunctionProfile>(), message, Error: message);

        public static NetTraceSampleResult Parse(byte[] data, TimeSpan elapsed, bool truncated)
        {
            if (data.Length < 32 || Encoding.ASCII.GetString(data, 0, 8) != "Nettrace")
                return ParseError("Unsupported or invalid NetTrace stream: missing 'Nettrace' magic header (only NetTrace v4 is supported).");

            int pos = 8;
            int sigLen = (int)ReadU32(data, ref pos);
            if (sigLen <= 0 || pos + sigLen > data.Length)
                return ParseError("Truncated FastSerialization signature in NetTrace stream.");
            var fastSerSig = Encoding.ASCII.GetString(data, pos, sigLen);
            if (!string.Equals(fastSerSig, "!FastSerialization.1", StringComparison.Ordinal))
                return ParseError($"Unsupported NetTrace FastSerialization header '{fastSerSig}' (expected '!FastSerialization.1' for NetTrace v4).");
            pos += sigLen;

            int ptrSize = 8;
            bool sawTraceHeader = false;
            var blocks = new List<(string Name, int Offset, int Length)>();

            while (pos < data.Length)
            {
                byte tag = data[pos++];
                if (tag == 0x01) break; // NullReference marks end of stream
                if (tag != 0x05)
                    return ParseError($"Unexpected FastSerialization object tag 0x{tag:X2} at offset {pos - 1}.");
                if (pos + 2 > data.Length || data[pos] != 0x05 || data[pos + 1] != 0x01)
                    return ParseError($"Malformed FastSerialization TypeObject header at offset {pos}.");
                pos += 2;

                if (pos + 12 > data.Length)
                    return ParseError("Truncated NetTrace TypeObject version header.");
                uint version = ReadU32(data, ref pos);
                uint minReaderVersion = ReadU32(data, ref pos);
                int nameLen = (int)ReadU32(data, ref pos);
                if (nameLen < 0 || pos + nameLen >= data.Length)
                    return ParseError("Truncated NetTrace TypeObject name.");
                var typeName = Encoding.ASCII.GetString(data, pos, nameLen);
                pos += nameLen;
                if (data[pos++] != 0x06)
                    return ParseError($"Missing EndObject marker for TypeObject '{typeName}'.");

                if (typeName == "Trace")
                {
                    if (version != SupportedNetTraceVersion || minReaderVersion > SupportedNetTraceVersion)
                    {
                        return ParseError(
                            $"Unsupported NetTrace format version {version} (minReaderVersion={minReaderVersion}); " +
                            $"this parser only supports NetTrace v{SupportedNetTraceVersion}.");
                    }
                    if (pos + 48 > data.Length)
                        return ParseError("Truncated NetTrace Trace header.");
                    sawTraceHeader = true;
                    pos += 32; // SYSTEMTIME (16) + SyncTimeQPC (8) + QPCFreq (8)
                    ptrSize = (int)ReadU32(data, ref pos);
                    if (ptrSize != 4 && ptrSize != 8)
                        return ParseError($"Unsupported NetTrace pointer size {ptrSize}.");
                    pos += 12; // ProcessId (4) + NumberOfProcessors (4) + ExpectedCPUSamplingRate (4)
                }
                else
                {
                    if (minReaderVersion > SupportedNetTraceVersion)
                    {
                        return ParseError(
                            $"Unsupported NetTrace block '{typeName}' version {version} (minReaderVersion={minReaderVersion}); " +
                            $"this parser only supports NetTrace v{SupportedNetTraceVersion}.");
                    }
                    if (pos + 4 > data.Length) break;
                    int blockSize = (int)ReadU32(data, ref pos);
                    pos += (-pos) & 3; // 4-byte alignment before block payload
                    if (blockSize < 0 || pos + blockSize > data.Length) break;
                    blocks.Add((typeName, pos, blockSize));
                    pos += blockSize;
                }

                if (pos >= data.Length || data[pos++] != 0x06) break; // EndObject (object)
            }

            if (!sawTraceHeader)
                return ParseError("NetTrace stream ended without a valid v4 Trace header.");

            var metadata = new Dictionary<uint, MetadataInfo>();
            var stacks = new Dictionary<uint, ulong[]>();
            var methods = new List<MethodRange>();
            var managedSamples = new List<(ulong ThreadId, uint StackId)>();
            var externalSamples = new List<(ulong ThreadId, uint StackId)>();
            var sampledThreads = new HashSet<ulong>();

            foreach (var (name, offset, length) in blocks)
            {
                if (name == "MetadataBlock")
                {
                    ParseEventBlock(data, offset, length, (_, _, _, plOff, plLen) =>
                    {
                        if (plLen < 24) return;
                        int q = plOff;
                        int end = plOff + plLen;
                        uint mid = ReadU32(data, ref q);
                        string provider = ReadUtf16Z(data, ref q, end);
                        if (q + 4 > end) return;
                        uint eventId = ReadU32(data, ref q);
                        metadata[mid] = new MetadataInfo(provider, eventId);
                    });
                }
                else if (name == "StackBlock")
                {
                    int p = offset;
                    int end = offset + length;
                    if (p + 8 > end) continue;
                    uint firstId = ReadU32(data, ref p);
                    uint count = ReadU32(data, ref p);
                    for (uint i = 0; i < count && p + 4 <= end; i++)
                    {
                        int sz = (int)ReadU32(data, ref p);
                        if (sz < 0 || p + sz > end) break;
                        int frameCount = sz / ptrSize;
                        var ips = new ulong[frameCount];
                        for (int k = 0; k < frameCount; k++)
                            ips[k] = ptrSize == 8 ? ReadU64(data, ref p) : ReadU32(data, ref p);
                        stacks[firstId + i] = ips;
                    }
                }
                else if (name == "EventBlock")
                {
                    ParseEventBlock(data, offset, length, (mid, tid, sid, plOff, plLen) =>
                    {
                        if (!metadata.TryGetValue(mid, out var info)) return;

                        if (info.Provider == "Microsoft-DotNETCore-SampleProfiler")
                        {
                            // Event payload: 4-byte ThreadSampleType (1 = External/Wait, 2 = Managed/Running).
                            uint sampleType = plLen >= 4
                                ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(plOff, 4))
                                : 2u;
                            sampledThreads.Add(tid);
                            if (sampleType == 2u)
                                managedSamples.Add((tid, sid));
                            else
                                externalSamples.Add((tid, sid));
                        }
                        else if ((info.Provider == "Microsoft-Windows-DotNETRuntime"
                                  || info.Provider == "Microsoft-Windows-DotNETRuntimeRundown")
                                 && (info.EventId == 143 || info.EventId == 144)
                                 && plLen >= 36)
                        {
                            // MethodLoadVerbose / MethodDCStartVerbose (143) / MethodDCStopVerbose (144)
                            // MethodID(8), ModuleID(8), MethodStartAddress(8), MethodSize(4), Token(4), Flags(4),
                            // Namespace(UTF-16Z), MethodName(UTF-16Z), Signature(UTF-16Z)
                            int q = plOff + 16;
                            int end = plOff + plLen;
                            ulong startAddr = ReadU64(data, ref q);
                            uint mSize = ReadU32(data, ref q);
                            q += 8; // token + flags
                            if (startAddr == 0 || mSize == 0 || q >= end) return;
                            string ns = ReadUtf16Z(data, ref q, end);
                            string mName = ReadUtf16Z(data, ref q, end);
                            if (string.IsNullOrEmpty(mName)) return;
                            string full = string.IsNullOrEmpty(ns) ? mName : $"{ns}.{mName}";
                            methods.Add(new MethodRange(startAddr, startAddr + mSize, ns, mName, full));
                        }
                    });
                }
            }

            // Prefer active Managed CPU samples (type 2); if the process was completely idle and
            // produced only waiting/external samples, keep the result clean with 0 managed samples.
            var activeSamples = managedSamples;
            methods.Sort((a, b) =>
            {
                int cmp = a.Start.CompareTo(b.Start);
                return cmp != 0 ? cmp : b.End.CompareTo(a.End);
            });

            var selfCounts = new Dictionary<string, (string ClassName, string MethodName, int Self, int Total)>(StringComparer.Ordinal);
            foreach (var (_, sid) in activeSamples)
            {
                if (!stacks.TryGetValue(sid, out var ips) || ips.Length == 0) continue;

                var resolved = new List<MethodRange>(ips.Length);
                foreach (var ip in ips)
                {
                    if (TryResolve(methods, ip, out var m))
                        resolved.Add(m);
                }
                if (resolved.Count == 0) continue;

                // Leaf frame is index 0; attribute self time to leaf and total time once per unique frame on the stack.
                var leaf = resolved[0];
                if (selfCounts.TryGetValue(leaf.FullName, out var leafEntry))
                    selfCounts[leaf.FullName] = (leafEntry.ClassName, leafEntry.MethodName, leafEntry.Self + 1, leafEntry.Total);
                else
                    selfCounts[leaf.FullName] = (leaf.ClassName, leaf.MethodName, 1, 0);

                var seenOnStack = new HashSet<string>(StringComparer.Ordinal);
                foreach (var frame in resolved)
                {
                    if (!seenOnStack.Add(frame.FullName)) continue;
                    if (selfCounts.TryGetValue(frame.FullName, out var entry))
                        selfCounts[frame.FullName] = (entry.ClassName, entry.MethodName, entry.Self, entry.Total + 1);
                    else
                        selfCounts[frame.FullName] = (frame.ClassName, frame.MethodName, 0, 1);
                }
            }

            // Each Microsoft-DotNETCore-SampleProfiler tick is ~1 ms per sampled thread.
            double msPerSample = SamplePeriodMs;
            var functions = selfCounts.Values
                .Select(v => new FunctionProfile(
                    MethodName: v.MethodName,
                    ClassName: v.ClassName,
                    SelfMs: Math.Round(v.Self * msPerSample, 2),
                    CumulativeMs: Math.Round(v.Total * msPerSample, 2),
                    SampleCount: v.Total))
                .OrderByDescending(f => f.CumulativeMs)
                .ThenByDescending(f => f.SelfMs)
                .ToList();

            string? note = truncated ? "NetTrace buffer reached 64 MB cap; tail samples were dropped." : null;
            return new NetTraceSampleResult(
                TotalSamples: activeSamples.Count,
                ManagedSamples: managedSamples.Count,
                ExternalSamples: externalSamples.Count,
                SampledThreads: sampledThreads.Count,
                Functions: functions,
                DiagnosticNote: note);
        }

        private static bool TryResolve(List<MethodRange> methods, ulong ip, out MethodRange found)
        {
            int lo = 0, hi = methods.Count - 1, idx = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (methods[mid].Start <= ip)
                {
                    idx = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            while (idx >= 0)
            {
                var candidate = methods[idx];
                if (ip >= candidate.Start && ip < candidate.End)
                {
                    found = candidate;
                    return true;
                }
                if (ip - candidate.Start > 0x100000) break;
                idx--;
            }

            found = default;
            return false;
        }

        private static void ParseEventBlock(
            byte[] data,
            int offset,
            int length,
            Action<uint, ulong, uint, int, int> onEvent)
        {
            int end = offset + length;
            if (length < 4) return;
            int hdrSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 2, 2));
            bool compressed = (flags & 1) != 0;
            int p = offset + hdrSize;

            uint metaId = 0;
            ulong threadId = 0;
            uint stackId = 0;
            int payloadSize = 0;

            while (p < end)
            {
                if (compressed)
                {
                    byte hf = data[p++];
                    if ((hf & 0x01) != 0) metaId = (uint)ReadVarUInt(data, ref p, end);
                    if ((hf & 0x02) != 0)
                    {
                        _ = ReadVarUInt(data, ref p, end); // sequence delta
                        _ = ReadVarUInt(data, ref p, end); // capture thread id
                        _ = ReadVarUInt(data, ref p, end); // capture proc number
                    }
                    if ((hf & 0x04) != 0) threadId = ReadVarUInt(data, ref p, end);
                    if ((hf & 0x08) != 0) stackId = (uint)ReadVarUInt(data, ref p, end);
                    _ = ReadVarUInt(data, ref p, end); // timestamp delta
                    if ((hf & 0x10) != 0) p += 16; // activityId
                    if ((hf & 0x20) != 0) p += 16; // relatedActivityId
                    // 0x40 = Sorted flag (0 bytes)
                    if ((hf & 0x80) != 0) payloadSize = (int)ReadVarUInt(data, ref p, end);
                    if (payloadSize < 0 || p + payloadSize > end) break;
                    onEvent(metaId, threadId, stackId, p, payloadSize);
                    p += payloadSize;
                }
                else
                {
                    if (p + 76 > end) break;
                    metaId = ReadU32(data, ref p);
                    _ = ReadU32(data, ref p); // sequence
                    threadId = ReadU64(data, ref p);
                    _ = ReadU64(data, ref p); // captureThreadId
                    _ = ReadU32(data, ref p); // captureProcNumber
                    stackId = ReadU32(data, ref p);
                    _ = ReadU64(data, ref p); // timestamp
                    p += 32; // activityId + relatedActivityId
                    payloadSize = (int)ReadU32(data, ref p);
                    if (payloadSize < 0 || p + payloadSize > end) break;
                    onEvent(metaId, threadId, stackId, p, payloadSize);
                    p += payloadSize;
                }
            }
        }

        private static uint ReadU32(byte[] data, ref int pos)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            return v;
        }

        private static ulong ReadU64(byte[] data, ref int pos)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(pos, 8));
            pos += 8;
            return v;
        }

        private static ulong ReadVarUInt(byte[] data, ref int pos, int end)
        {
            ulong val = 0;
            int shift = 0;
            while (pos < end)
            {
                byte b = data[pos++];
                val |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return val;
                shift += 7;
                if (shift > 63) break;
            }
            return val;
        }

        private static string ReadUtf16Z(byte[] data, ref int pos, int end)
        {
            int start = pos;
            while (pos + 1 < end && (data[pos] != 0 || data[pos + 1] != 0))
                pos += 2;
            string s = Encoding.Unicode.GetString(data, start, pos - start);
            if (pos + 1 < end) pos += 2; // consume null terminator
            return s;
        }
    }
}
