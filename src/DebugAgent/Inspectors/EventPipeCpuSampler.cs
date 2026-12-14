using System.Buffers.Binary;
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

/// <summary>One allocation tick of the runtime (about one per 100 KB allocated): bytes, type, the first resolved frame, and whether the stack runs through the sampler.</summary>
internal sealed record AllocTick(ulong Bytes, string TypeName, int HeapIndex, ulong ObjectSize, string? LeafFrame, bool FromSampler = false);

internal sealed record AllocTraceResult(
    int TickCount,
    List<AllocTick> Ticks,
    int? TickBytes,
    int HeapCount,
    bool HadStacks,
    bool Truncated,
    string? Error,
    int TicksWithoutStack = 0,
    long BytesUnattributed = 0);

/// <summary>
/// The CPU sampling profile over the process's EventPipe session: <c>Microsoft-DotNETCore-SampleProfiler</c>
/// across every managed thread, parsed from the NetTrace v4 stream with rundown method symbols.
/// </summary>
internal sealed class EventPipeCpuSampler
{
    private static readonly EventPipeProvider[] Providers =
    {
        // keywords = 0, level = Informational (4): thread samples of every managed thread.
        new EventPipeProvider("Microsoft-DotNETCore-SampleProfiler", 0, 4),
    };

    private readonly EventPipeTraceSession _session;

    private EventPipeCpuSampler(EventPipeTraceSession session) => _session = session;

    public static bool TryStart(out EventPipeCpuSampler? sampler, out string? unavailableReason)
    {
        if (!EventPipeTraceSession.TryStart(Providers, out var session, out unavailableReason))
        {
            sampler = null;
            return false;
        }

        sampler = new EventPipeCpuSampler(session!);
        return true;
    }

    public NetTraceSampleResult StopAndParse(TimeSpan elapsed, CancellationToken cancellationToken = default)
    {
        var (bytes, length, truncated) = _session.StopAndCollect(cancellationToken);
        try
        {
            if (length == 0)
            {
                const string err = "EventPipe stream produced no trace bytes.";
                return new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(), err, Error: err);
            }

            try
            {
                return NetTraceParsing.NetTraceParser.Parse(bytes, elapsed, truncated, length);
            }
            catch (Exception ex)
            {
                var err = $"NetTrace parse failed: {ex.Message}";
                return new NetTraceSampleResult(0, 0, 0, 0, new List<FunctionProfile>(), err, Error: err);
            }
        }
        finally
        {
            EventPipeTraceSession.ReturnTrace(bytes);
        }
    }
}

/// <summary>
/// The allocation profile over the process's EventPipe session: the runtime's GC allocation tick events
/// (<c>Microsoft-Windows-DotNETRuntime</c>, GC keyword) with their calling stacks.
/// </summary>
internal static class EventPipeAllocSampler
{
    private static readonly EventPipeProvider[] Providers =
    {
        // keyword 0x1 = GC (GCAllocationTick, eventId 10), level Verbose (5).
        new EventPipeProvider("Microsoft-Windows-DotNETRuntime", 0x1, 5),
    };

    public static bool TryStart(out EventPipeTraceSession? session, out string? unavailableReason) =>
        EventPipeTraceSession.TryStart(Providers, out session, out unavailableReason);

    /// <summary>Stops the session (rundown) and returns the pooled trace buffer; the session is disposed whatever happens.</summary>
    public static (byte[] Bytes, int Length, bool Truncated) Collect(EventPipeTraceSession session, CancellationToken cancellationToken = default) =>
        session.StopAndCollect(cancellationToken);

    public static AllocTraceResult Parse(byte[] bytes, int length, bool truncated)
    {
        try
        {
            if (length == 0)
            {
                const string err = "EventPipe stream produced no trace bytes.";
                return new AllocTraceResult(0, new List<AllocTick>(), null, 0, false, truncated, err);
            }

            return NetTraceParsing.NetTraceParser.ParseAllocationTicks(bytes, truncated, length);
        }
        catch (Exception ex)
        {
            return new AllocTraceResult(0, new List<AllocTick>(), null, 0, false, truncated, $"NetTrace parse failed: {ex.Message}");
        }
    }

    /// <summary>Returns the trace buffer of <see cref="Collect"/> to the pool (call after <see cref="Parse"/>, also when it threw).</summary>
    public static void ReturnTrace(byte[] bytes) => EventPipeTraceSession.ReturnTrace(bytes);
}

/// <summary>
/// Minimal NetTrace v4 (FastSerialization) reader: loads metadata, stacks and rundown method symbols once and
/// feeds every event to the caller; <see cref="NetTraceParser.Parse"/> aggregates SampleProfiler CPU samples and
/// <see cref="NetTraceParser.ParseAllocationTicks"/> aggregates GC allocation ticks. Method names are decoded
/// lazily, only for the frames a stack actually refers to. Unsupported formats return an error.
/// </summary>
internal static class NetTraceParsing
{
    internal static class NetTraceParser
    {
        private const uint SupportedNetTraceVersion = 4;
        private const uint MethodLoadVerboseEventId = 143;   // MethodLoadVerbose / MethodDCStartVerbose
        private const uint MethodDcStopVerboseEventId = 144; // MethodDCStopVerbose (rundown symbols)
        private const uint GcAllocationTickEventId = 10;     // GCAllocationTick_V3 / V4

        private readonly record struct MetadataInfo(string Provider, uint EventId, uint Version);

        // A method's code range and where its names sit in the trace; the names are decoded on first use.
        private readonly record struct MethodEntry(ulong Start, ulong End, int PayloadOffset, int PayloadLength);

        private readonly record struct MethodNames(string ClassName, string MethodName, string FullName);

        private sealed class TraceModel
        {
            public readonly byte[] Data;
            public readonly int Limit;
            public readonly Dictionary<uint, MetadataInfo> Metadata = new();
            public readonly Dictionary<uint, ulong[]> Stacks = new();
            public readonly List<MethodEntry> Methods = new();
            private readonly Dictionary<int, MethodNames> _names = new();
            public int PtrSize = 8;
            public bool Truncated;

            public TraceModel(byte[] data, int limit, bool truncated)
            {
                Data = data;
                Limit = limit;
                Truncated = truncated;
            }

            public void IndexMethods() => Methods.Sort((a, b) =>
            {
                var cmp = a.Start.CompareTo(b.Start);
                return cmp != 0 ? cmp : b.End.CompareTo(a.End);
            });

            public bool TryResolve(ulong ip, out int index)
            {
                int lo = 0, hi = Methods.Count - 1, idx = -1;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (Methods[mid].Start <= ip)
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
                    var candidate = Methods[idx];
                    if (ip >= candidate.Start && ip < candidate.End)
                    {
                        index = idx;
                        return true;
                    }
                    if (ip - candidate.Start > 0x100000) break;
                    idx--;
                }

                index = -1;
                return false;
            }

            public MethodNames NamesOf(int index)
            {
                if (_names.TryGetValue(index, out var names)) return names;
                var entry = Methods[index];
                names = DecodeNames(Data, entry.PayloadOffset, entry.PayloadLength);
                _names[index] = names;
                return names;
            }

            // The stack a stack id denotes at this point of the stream. EventPipe reuses stack ids within a
            // session (a later StackBlock redefines an id), so a stack must be taken when the event is read,
            // never looked up after the whole trace was loaded.
            public ulong[]? StackAt(uint stackId) => Stacks.TryGetValue(stackId, out var ips) ? ips : null;

            public string? LeafName(ulong[]? ips) =>
                ips is { Length: > 0 } && TryResolve(ips[0], out var index) ? NamesOf(index).FullName : null;

            /// <summary>True when any frame of the stack is code of this library (the sampler's own allocation).</summary>
            public bool RunsThroughSampler(ulong[]? ips)
            {
                if (ips == null) return false;
                foreach (var ip in ips)
                {
                    if (TryResolve(ip, out var index) && NamesOf(index).FullName.StartsWith("DebugAgents.", StringComparison.Ordinal))
                        return true;
                }
                return false;
            }

            // MethodID(8), ModuleID(8), MethodStartAddress(8), MethodSize(4), Token(4), Flags(4),
            // Namespace(UTF-16Z), MethodName(UTF-16Z), Signature(UTF-16Z)
            private static MethodNames DecodeNames(byte[] data, int offset, int length)
            {
                int q = offset + 16;
                int end = offset + length;
                ulong startAddr = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(q, 8)); q += 8;
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4)); q += 4;
                q += 8; // token + flags
                string ns = ReadUtf16Z(data, ref q, end);
                string methodName = ReadUtf16Z(data, ref q, end);
                string full = string.IsNullOrEmpty(ns) ? methodName : $"{ns}.{methodName}";
                return new MethodNames(ns, methodName, full);
            }
        }

        private static NetTraceSampleResult ParseError(string message) =>
            new(0, 0, 0, 0, new List<FunctionProfile>(), message, Error: message);

        public static NetTraceSampleResult Parse(byte[] data, TimeSpan elapsed, bool truncated) =>
            Parse(data, elapsed, truncated, data.Length);

        public static NetTraceSampleResult Parse(byte[] data, TimeSpan elapsed, bool truncated, int length)
        {
            var managedSamples = new List<(ulong ThreadId, ulong[]? Stack)>();
            var externalSamples = new List<(ulong ThreadId, ulong[]? Stack)>();
            var sampledThreads = new HashSet<ulong>();

            var model = Load(data, length, truncated, (m, mid, tid, sid, plOff, plLen) =>
            {
                if (!m.Metadata.TryGetValue(mid, out var info)) return;
                if (info.Provider != "Microsoft-DotNETCore-SampleProfiler") return;

                // Event payload: 4-byte ThreadSampleType (1 = External/Wait, 2 = Managed/Running).
                uint sampleType = plLen >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(plOff, 4)) : 2u;
                sampledThreads.Add(tid);
                var stack = m.StackAt(sid); // now: the id may be redefined later in the stream
                if (sampleType == 2u) managedSamples.Add((tid, stack));
                else externalSamples.Add((tid, stack));
            }, out var error);
            if (model == null) return ParseError(error ?? "NetTrace stream could not be read.");

            model.IndexMethods();
            var selfCounts = new Dictionary<string, (string ClassName, string MethodName, int Self, int Total)>(StringComparer.Ordinal);
            foreach (var (_, ips) in managedSamples)
            {
                if (ips == null || ips.Length == 0) continue;

                var resolved = new List<int>(ips.Length);
                foreach (var ip in ips)
                {
                    if (model.TryResolve(ip, out var index))
                        resolved.Add(index);
                }
                if (resolved.Count == 0) continue;

                // Leaf frame is index 0; attribute self time to leaf and total time once per unique frame on the stack.
                var leafNames = model.NamesOf(resolved[0]);
                var leafKey = leafNames.FullName;
                if (selfCounts.TryGetValue(leafKey, out var leafEntry))
                    selfCounts[leafKey] = (leafEntry.ClassName, leafEntry.MethodName, leafEntry.Self + 1, leafEntry.Total);
                else
                    selfCounts[leafKey] = (leafNames.ClassName, leafNames.MethodName, 1, 0);

                var seenOnStack = new HashSet<string>(StringComparer.Ordinal);
                foreach (var index in resolved)
                {
                    var names = model.NamesOf(index);
                    if (!seenOnStack.Add(names.FullName)) continue;
                    if (selfCounts.TryGetValue(names.FullName, out var entry))
                        selfCounts[names.FullName] = (entry.ClassName, entry.MethodName, entry.Self, entry.Total + 1);
                    else
                        selfCounts[names.FullName] = (names.ClassName, names.MethodName, 0, 1);
                }
            }

            // Each Microsoft-DotNETCore-SampleProfiler tick is ~1 ms per sampled thread.
            const double msPerSample = 1;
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

            string? note = model.Truncated ? "NetTrace buffer reached 64 MB cap; tail samples were dropped." : null;
            return new NetTraceSampleResult(
                TotalSamples: managedSamples.Count,
                ManagedSamples: managedSamples.Count,
                ExternalSamples: externalSamples.Count,
                SampledThreads: sampledThreads.Count,
                Functions: functions,
                DiagnosticNote: note);
        }

        public static AllocTraceResult ParseAllocationTicks(byte[] data, bool truncated) =>
            ParseAllocationTicks(data, truncated, data.Length);

        public static AllocTraceResult ParseAllocationTicks(byte[] data, bool truncated, int length)
        {
            var ticks = new List<AllocTick>();
            var tickStacks = new List<ulong[]?>();
            var heaps = new HashSet<int>();

            var model = Load(data, length, truncated, (m, mid, tid, sid, plOff, plLen) =>
            {
                if (!m.Metadata.TryGetValue(mid, out var info)) return;
                if (info.Provider != "Microsoft-Windows-DotNETRuntime" || info.EventId != GcAllocationTickEventId) return;

                // The stack as this id denotes right now (ids are reused later in the stream).
                var stack = m.StackAt(sid);

                // GCAllocationTick_V3: AllocationAmount (u32), AllocationKind (u32), ClrInstanceID (u16),
                // AllocationAmount64 (u64), TypeID (ptr), TypeName (UTF-16Z), HeapIndex (u32), Address (ptr);
                // V4 appends ObjectSize (u64).
                int q = plOff;
                int end = plOff + plLen;
                if (q + 22 + m.PtrSize > end) return;
                uint amount32 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4));
                q += 4;                                   // AllocationAmount
                q += 4;                                   // AllocationKind
                q += 2;                                   // ClrInstanceID
                ulong amount64 = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(q, 8));
                q += 8;                                   // AllocationAmount64
                q += m.PtrSize;                           // TypeID
                string typeName = ReadUtf16Z(data, ref q, end);
                int heapIndex = 0;
                ulong objectSize = 0;
                if (q + 4 <= end)
                {
                    heapIndex = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(q, 4));
                    q += 4;                               // HeapIndex
                }
                if (q + m.PtrSize <= end) q += m.PtrSize; // Address
                if (info.Version >= 4 && q + 8 <= end)
                {
                    objectSize = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(q, 8)); // ObjectSize (V4)
                }

                heaps.Add(heapIndex);
                ticks.Add(new AllocTick(amount64 != 0 ? amount64 : amount32, typeName, heapIndex, objectSize, null));
                tickStacks.Add(stack);
            }, out var error);
            if (model == null)
                return new AllocTraceResult(0, new List<AllocTick>(), null, 0, false, truncated, error ?? "NetTrace stream could not be read.");

            model.IndexMethods();
            int withStacks = 0;
            int withoutStack = 0;
            long unattributed = 0;
            for (int i = 0; i < ticks.Count; i++)
            {
                var leaf = model.LeafName(tickStacks[i]);
                if (leaf != null)
                {
                    withStacks++;
                }
                else
                {
                    // Either the runtime attached no stack to the tick, or its frames are not in the rundown.
                    withoutStack++;
                    unattributed += (long)ticks[i].Bytes;
                }
                ticks[i] = ticks[i] with { LeafFrame = leaf, FromSampler = model.RunsThroughSampler(tickStacks[i]) };
            }

            // The interval the runtime reports: the median allocation amount carried by the ticks
            // (each tick fires after about that many bytes were allocated on a heap).
            int? tickBytes = null;
            if (ticks.Count > 0)
            {
                var amounts = ticks.Select(t => (long)t.Bytes).OrderBy(v => v).ToList();
                tickBytes = (int)Math.Clamp(amounts[amounts.Count / 2], 0, int.MaxValue);
            }

            return new AllocTraceResult(
                TickCount: ticks.Count,
                Ticks: ticks,
                TickBytes: tickBytes,
                HeapCount: heaps.Count,
                HadStacks: withStacks > 0,
                Truncated: model.Truncated,
                Error: null,
                TicksWithoutStack: withoutStack,
                BytesUnattributed: unattributed);
        }

        private delegate void EventVisitor(TraceModel model, uint metaId, ulong threadId, uint stackId, int payloadOffset, int payloadLength);

        /// <summary>Reads the FastSerialization stream: metadata, stacks and method symbols into the model, every event to <paramref name="onEvent"/>.</summary>
        private static TraceModel? Load(byte[] data, int limit, bool truncated, EventVisitor onEvent, out string? error)
        {
            error = null;
            if (limit < 32 || Encoding.ASCII.GetString(data, 0, 8) != "Nettrace")
            {
                error = "Unsupported or invalid NetTrace stream: missing 'Nettrace' magic header (only NetTrace v4 is supported).";
                return null;
            }

            int pos = 8;
            uint sigLen = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (sigLen == 0 || pos + sigLen > limit)
            {
                error = "Truncated FastSerialization signature in NetTrace stream.";
                return null;
            }
            var fastSerSig = Encoding.ASCII.GetString(data, pos, (int)sigLen);
            if (!string.Equals(fastSerSig, "!FastSerialization.1", StringComparison.Ordinal))
            {
                error = $"Unsupported NetTrace FastSerialization header '{fastSerSig}' (expected '!FastSerialization.1' for NetTrace v4).";
                return null;
            }
            pos += (int)sigLen;

            var model = new TraceModel(data, limit, truncated);
            bool sawTraceHeader = false;

            while (pos < limit)
            {
                byte tag = data[pos++];
                if (tag == 0x01) break; // NullReference marks end of stream
                if (tag != 0x05)
                {
                    error = $"Unexpected FastSerialization object tag 0x{tag:X2} at offset {pos - 1}.";
                    return null;
                }
                if (pos + 2 > limit || data[pos] != 0x05 || data[pos + 1] != 0x01)
                {
                    error = $"Malformed FastSerialization TypeObject header at offset {pos}.";
                    return null;
                }
                pos += 2;

                if (pos + 12 > limit)
                {
                    error = "Truncated NetTrace TypeObject version header.";
                    return null;
                }
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
                uint minReaderVersion = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
                int nameLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
                if (nameLen < 0 || pos + nameLen >= limit)
                {
                    error = "Truncated NetTrace TypeObject name.";
                    return null;
                }
                var typeName = Encoding.ASCII.GetString(data, pos, nameLen);
                pos += nameLen;
                if (pos >= limit || data[pos++] != 0x06)
                {
                    error = $"Missing EndObject marker for TypeObject '{typeName}'.";
                    return null;
                }

                if (typeName == "Trace")
                {
                    if (version != SupportedNetTraceVersion || minReaderVersion > SupportedNetTraceVersion)
                    {
                        error = $"Unsupported NetTrace format version {version} (minReaderVersion={minReaderVersion}); this parser only supports NetTrace v{SupportedNetTraceVersion}.";
                        return null;
                    }
                    if (pos + 48 > limit)
                    {
                        error = "Truncated NetTrace Trace header.";
                        return null;
                    }
                    sawTraceHeader = true;
                    pos += 32; // SYSTEMTIME (16) + SyncTimeQPC (8) + QPCFreq (8)
                    model.PtrSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
                    if (model.PtrSize != 4 && model.PtrSize != 8)
                    {
                        error = $"Unsupported NetTrace pointer size {model.PtrSize}.";
                        return null;
                    }
                    pos += 12; // ProcessId (4) + NumberOfProcessors (4) + ExpectedCPUSamplingRate (4)
                }
                else
                {
                    if (minReaderVersion > SupportedNetTraceVersion)
                    {
                        error = $"Unsupported NetTrace block '{typeName}' version {version} (minReaderVersion={minReaderVersion}); this parser only supports NetTrace v{SupportedNetTraceVersion}.";
                        return null;
                    }
                    if (pos + 4 > limit) break;
                    int blockSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4)); pos += 4;
                    pos += (-pos) & 3; // 4-byte alignment before block payload
                    if (blockSize < 0 || pos + blockSize > limit) break;
                    ParseBlock(model, typeName, pos, blockSize, onEvent);
                    pos += blockSize;
                }

                if (pos >= limit || data[pos++] != 0x06) break; // EndObject (object)
            }

            if (!sawTraceHeader)
            {
                error = "NetTrace stream ended without a valid v4 Trace header.";
                return null;
            }
            return model;
        }

        private static void ParseBlock(TraceModel model, string blockType, int offset, int length, EventVisitor onEvent)
        {
            var data = model.Data;
            switch (blockType)
            {
                case "MetadataBlock":
                    WalkEvents(data, offset, length, (mid, tid, sid, plOff, plLen) =>
                    {
                        int q = plOff;
                        int end = plOff + plLen;
                        if (plLen < 24) return;
                        uint id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4)); q += 4;
                        string provider = ReadUtf16Z(data, ref q, end);
                        if (q + 4 > end) return;
                        uint eventId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4)); q += 4;
                        _ = ReadUtf16Z(data, ref q, end); // event name
                        if (q + 8 > end) return;
                        q += 8; // keywords
                        if (q + 4 > end) return;
                        uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4));
                        model.Metadata[id] = new MetadataInfo(provider, eventId, version);
                        _ = (tid, sid);
                    });
                    break;

                case "StackBlock":
                {
                    // A StackBlock has no event header: firstStackId (u32), count (u32), then count stacks of
                    // size-prefixed instruction pointers.
                    int p = offset;
                    int end = offset + length;
                    if (length < 8) break;
                    uint firstId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                    for (uint i = 0; i < count && p + 4 <= end; i++)
                    {
                        int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                        if (size < 0 || p + size > end) break;
                        int frames = size / model.PtrSize;
                        var ips = new ulong[frames];
                        for (int k = 0; k < frames; k++)
                        {
                            ips[k] = model.PtrSize == 8
                                ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p, 8))
                                : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4));
                            p += model.PtrSize;
                        }
                        model.Stacks[firstId + i] = ips;
                    }
                    break;
                }

                case "EventBlock":
                    WalkEvents(data, offset, length, (mid, tid, sid, plOff, plLen) =>
                    {
                        // Rundown method symbols (MethodLoadVerbose / MethodDCStopVerbose) feed the resolver;
                        // their names are decoded later, only for frames a stack refers to.
                        if (model.Metadata.TryGetValue(mid, out var info)
                            && (info.Provider == "Microsoft-Windows-DotNETRuntime" || info.Provider == "Microsoft-Windows-DotNETRuntimeRundown")
                            && (info.EventId == MethodLoadVerboseEventId || info.EventId == MethodDcStopVerboseEventId)
                            && plLen >= 36)
                        {
                            int q = plOff + 16;
                            ulong startAddr = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(q, 8)); q += 8;
                            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(q, 4)); q += 4;
                            if (startAddr != 0 && size != 0)
                                model.Methods.Add(new MethodEntry(startAddr, startAddr + size, plOff, plLen));
                            return;
                        }

                        onEvent(model, mid, tid, sid, plOff, plLen);
                    });
                    break;
            }
        }

        /// <summary>Walks the events of one block (compressed NetTrace v4 headers or the uncompressed envelope), payload by payload.</summary>
        private static void WalkEvents(byte[] data, int offset, int length, Action<uint, ulong, uint, int, int> onEvent)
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
                    metaId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                    p += 4; // sequence
                    threadId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(p, 8)); p += 8;
                    p += 8; // captureThreadId
                    p += 4; // captureProcNumber
                    stackId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                    p += 8; // timestamp
                    p += 32; // activityId + relatedActivityId
                    payloadSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4)); p += 4;
                    if (payloadSize < 0 || p + payloadSize > end) break;
                    onEvent(metaId, threadId, stackId, p, payloadSize);
                    p += payloadSize;
                }
            }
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
