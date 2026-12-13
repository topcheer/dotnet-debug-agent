using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DebugAgents;

/// <summary>
/// Ambient cancellation token for the currently executing tool call. Automatically populated
/// by <see cref="ToolRegistry.ExecuteAsync"/> for every tool (sync or async) so inspectors can
/// observe cancellation without exposing a token parameter in the LLM JSON schema.
/// </summary>
public static class ToolExecutionContext
{
    private static readonly AsyncLocal<CancellationToken> _current = new();

    /// <summary>Cancellation token for the active tool call, or <see cref="CancellationToken.None"/> outside a tool.</summary>
    public static CancellationToken CurrentToken => _current.Value;

    internal static IDisposable Push(CancellationToken token)
    {
        var previous = _current.Value;
        _current.Value = token;
        return new Scope(previous);
    }

    private sealed class Scope(CancellationToken previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }
}

/// <summary>
/// Marks a method as a debug tool discoverable by the agent.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class DebugToolAttribute : Attribute
{
    public string Name { get; }
    public string Description { get; }

    /// <summary>
    /// Marks a tool that changes runtime state or affects business data (GC, log levels,
    /// cache clears, non-safe HTTP to the host app). Mutating tools are hidden from the
    /// LLM and refused by <see cref="ToolRegistry.Execute"/> until
    /// DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true is set.
    /// </summary>
    public bool Mutating { get; set; }

    /// <summary>
    /// Optional per-tool timeout in seconds (0 = use registry default from
    /// <c>DEBUG_AGENT_TOOL_TIMEOUT_SECONDS</c>, default 30s).
    /// </summary>
    public int TimeoutSeconds { get; set; }

    public DebugToolAttribute(string name, string description)
    {
        Name = name;
        Description = description;
    }
}

/// <summary>
/// Describes a tool parameter for schema generation.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public class ToolParamAttribute : Attribute
{
    public string Description { get; }
    public bool Required { get; set; } = true;
    public ToolParamAttribute(string description)
    {
        Description = description;
    }
}

public class ToolDefinition
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public Func<Dictionary<string, object>, object> Func { get; set; } = _ => new();

    /// <summary>Optional delegate receiving the tool's <see cref="CancellationToken"/> directly.</summary>
    public Func<Dictionary<string, object>, CancellationToken, object>? FuncWithToken { get; set; }

    /// <summary>Optional async delegate receiving the tool's <see cref="CancellationToken"/> directly.</summary>
    public Func<Dictionary<string, object>, CancellationToken, Task<object>>? AsyncFunc { get; set; }

    public bool IsAsync { get; set; }

    /// <summary>Tool changes state; gated behind <see cref="GlobalRegistry.MutatingToolsAllowed"/>.</summary>
    public bool Mutating { get; set; }

    /// <summary>Optional per-tool timeout in seconds (0 = use registry default).</summary>
    public int TimeoutSeconds { get; set; }

    // Sub-second override for deterministic unit tests.
    internal TimeSpan? TimeoutOverride { get; set; }

    public Dictionary<string, ToolParamInfo> Params { get; set; } = new();
}

public class ToolParamInfo
{
    public string Type { get; set; } = "string";
    public string Description { get; set; } = "";
    public bool Required { get; set; } = true;
}

/// <summary>
/// Global registry for debug tools. Tools are auto-discovered via [DebugTool] attribute.
/// Supports both sync and async methods (returning Task or Task{T}).
/// </summary>
public class ToolRegistry
{
    // The global instance is shared by every engine and host; discovery re-registers all
    // tools on each engine construction, so writes and enumerations are serialised. An
    // unguarded Dictionary mutated while being enumerated yields null entries.
    public const int DefaultToolTimeoutSeconds = 30;
    public const int DefaultMaxInFlight = 32;
    public const int MaxConcurrentReadOnlyCalls = 4;

    private readonly object _gate = new();
    private readonly Dictionary<string, ToolDefinition> _tools = new();
    private readonly HashSet<Assembly> _discovered = new();
    private long _version;
    private List<object>? _cachedSchemas;
    private long _cachedSchemasVersion = -1;
    private bool _cachedSchemasAllowMutating;
    private int _maxInFlight = DefaultMaxInFlight;
    private int _inFlightCount;

    // Optional per-instance default timeout override (used by tests for sub-second deadlines).
    internal TimeSpan? DefaultTimeoutOverride { get; set; }

    internal int MaxInFlight
    {
        get => Volatile.Read(ref _maxInFlight);
        set => Volatile.Write(ref _maxInFlight, Math.Max(1, value));
    }

    internal int InFlightCount => Volatile.Read(ref _inFlightCount);

    /// <summary>
    /// Snapshot key that changes whenever tools are added/updated or the mutating-tools gate flips.
    /// Consumers caching derived views (such as the system prompt) compare against this stamp.
    /// </summary>
    internal (long Version, bool AllowMutating) CacheStamp
    {
        get
        {
            lock (_gate) return (_version, GlobalRegistry.MutatingToolsAllowed);
        }
    }

    public void Register(ToolDefinition tool)
    {
        lock (_gate)
        {
            _tools[tool.Name] = tool;
            _version++;
            _cachedSchemas = null;
        }
    }

    public ToolDefinition? Get(string name)
    {
        lock (_gate) return _tools.GetValueOrDefault(name);
    }

    /// <summary>The tools the LLM may currently be offered, sorted by name: mutating tools only while enabled.</summary>
    private List<ToolDefinition> Offered()
    {
        lock (_gate) return OfferedLocked(GlobalRegistry.MutatingToolsAllowed);
    }

    private List<ToolDefinition> OfferedLocked(bool allowMutating) =>
        _tools.Values
            .Where(t => !t.Mutating || allowMutating)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Names of the offered tools in deterministic Ordinal order (the same gate as <see cref="AllSchemas"/>).</summary>
    public List<string> OfferedNames() => Offered().Select(t => t.Name).ToList();

    /// <summary>
    /// Schemas for every tool the LLM may call, sorted by tool name and cached while the
    /// registry and mutating-tools gate are unchanged. Mutating tools are omitted while disabled.
    /// </summary>
    public List<object> AllSchemas()
    {
        var allowMutating = GlobalRegistry.MutatingToolsAllowed;
        lock (_gate)
        {
            if (_cachedSchemas != null
                && _cachedSchemasVersion == _version
                && _cachedSchemasAllowMutating == allowMutating)
            {
                return _cachedSchemas;
            }

            var schemas = OfferedLocked(allowMutating)
                .Select(t => (object)new
                {
                    type = "function",
                    function = new
                    {
                        name = t.Name,
                        description = t.Description,
                        parameters = new
                        {
                            type = "object",
                            properties = t.Params.ToDictionary(p => p.Key, p => (object)new { type = p.Value.Type, description = p.Value.Description }),
                            required = t.Params.Where(p => p.Value.Required).Select(p => p.Key).ToList(),
                        },
                    },
                })
                .ToList();

            _cachedSchemas = schemas;
            _cachedSchemasVersion = _version;
            _cachedSchemasAllowMutating = allowMutating;
            return schemas;
        }
    }

    public static string FormatTimeoutError(string name, TimeSpan limit)
    {
        var secs = limit.TotalSeconds;
        var num = Math.Abs(secs - Math.Round(secs)) < 1e-6
            ? ((long)Math.Round(secs)).ToString(CultureInfo.InvariantCulture)
            : secs.ToString("0.###", CultureInfo.InvariantCulture);
        return $"tool '{name}' timed out after {num} seconds";
    }

    /// <summary>Resolves the effective timeout for <paramref name="tool"/>.</summary>
    public TimeSpan EffectiveTimeout(ToolDefinition tool)
    {
        if (tool.TimeoutOverride.HasValue && tool.TimeoutOverride.Value > TimeSpan.Zero)
            return tool.TimeoutOverride.Value;
        if (tool.TimeoutSeconds > 0)
            return TimeSpan.FromSeconds(tool.TimeoutSeconds);
        if (DefaultTimeoutOverride.HasValue && DefaultTimeoutOverride.Value > TimeSpan.Zero)
            return DefaultTimeoutOverride.Value;
        return TimeSpan.FromSeconds(GlobalRegistry.DefaultToolTimeoutSeconds);
    }

    /// <summary>
    /// Reports whether invoking <paramref name="name"/> with <paramref name="args"/> should be
    /// treated as mutating (and therefore run serially): tools marked <see cref="ToolDefinition.Mutating"/>,
    /// plus <c>test_endpoint</c> / <c>batch_test_endpoints</c> calls carrying non-safe HTTP methods.
    /// </summary>
    public bool IsMutatingCall(string name, Dictionary<string, object>? args = null)
    {
        ToolDefinition? tool;
        lock (_gate) _tools.TryGetValue(name, out tool);
        if (tool == null) return false;
        if (tool.Mutating) return true;

        if (string.Equals(name, "test_endpoint", StringComparison.Ordinal))
        {
            var method = args != null && args.TryGetValue("method", out var m)
                ? ConvertValue(m, typeof(string))?.ToString()
                : "";
            return !GlobalRegistry.IsSafeHttpMethod(method);
        }

        if (string.Equals(name, "batch_test_endpoints", StringComparison.Ordinal)
            && args != null && args.TryGetValue("tests", out var rawTests))
        {
            var testsJson = ConvertValue(rawTests, typeof(string))?.ToString();
            if (!string.IsNullOrWhiteSpace(testsJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(testsJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object
                                && item.TryGetProperty("method", out var mp)
                                && mp.ValueKind == JsonValueKind.String
                                && !GlobalRegistry.IsSafeHttpMethod(mp.GetString()))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch { /* malformed JSON will be handled by the tool itself */ }
            }
        }

        return false;
    }

    private bool TryAcquireSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _inFlightCount);
            var max = Volatile.Read(ref _maxInFlight);
            if (current >= max) return false;
            if (Interlocked.CompareExchange(ref _inFlightCount, current + 1, current) == current)
                return true;
        }
    }

    private void ReleaseSlot() => Interlocked.Decrement(ref _inFlightCount);

    public object Execute(string name, Dictionary<string, object> args) =>
        ExecuteAsync(name, args, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Executes a registered tool asynchronously with the registry-wide timeout backstop,
    /// linked <see cref="CancellationToken"/> propagation, and bounded in-flight concurrency.
    /// Once the registry's own deadline fires, the returned error is always the standardized
    /// timeout error regardless of how the tool reacts to cancellation afterwards; a caller-initiated
    /// cancellation before the deadline preserves the tool's own result or error.
    /// </summary>
    public async Task<object> ExecuteAsync(string name, Dictionary<string, object> args, CancellationToken cancellationToken = default)
    {
        ToolDefinition? tool;
        lock (_gate) _tools.TryGetValue(name, out tool);

        if (tool == null)
            return new { error = $"Unknown tool: {name}" };
        if (tool.Mutating && !GlobalRegistry.MutatingToolsAllowed)
            return new { error = name + " is " + GlobalRegistry.ErrMutatingDisabled };

        // A required argument the model omitted never reaches the tool: the body would get
        // null (or 0/false) and either crash or echo a framework message such as
        // "Value cannot be null. (Parameter 'key')" instead of saying what is missing.
        var missing = tool.Params
            .Where(p => p.Value.Required && IsOmitted(args, p.Key))
            .Select(p => p.Key)
            .ToList();
        if (missing.Count > 0)
            return new { error = RequiredError(missing) };

        if (!TryAcquireSlot())
            return new { error = $"tool '{name}' rejected: too many tools already running ({MaxInFlight} in flight)" };

        var limit = EffectiveTimeout(tool);
        var deadlineCts = new CancellationTokenSource();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token);
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Register deadline callback before arming the timer. When deadlineCts fires,
        // deadlineCts.IsCancellationRequested flips true before linkedCts propagates cancellation,
        // so both this callback and the worker completion path agree on the exact timeout error.
        var deadlineReg = deadlineCts.Token.Register(() =>
        {
            tcs.TrySetResult(new { error = FormatTimeoutError(name, limit) });
        });
        deadlineCts.CancelAfter(limit);

        void CompleteSuccess(object? rawResult)
        {
            if (deadlineCts.IsCancellationRequested)
                tcs.TrySetResult(new { error = FormatTimeoutError(name, limit) });
            else
                tcs.TrySetResult(rawResult ?? new { });
        }

        void CompleteError(Exception e)
        {
            if (deadlineCts.IsCancellationRequested)
                tcs.TrySetResult(new { error = FormatTimeoutError(name, limit) });
            else
                tcs.TrySetResult(new { error = SecretMasker.RedactString(Unwrap(e).Message) });
        }

        void Cleanup()
        {
            ReleaseSlot();
            deadlineReg.Dispose();
            linkedCts.Dispose();
            deadlineCts.Dispose();
        }

        async Task ObserveUnexpectedTaskAsync(Task task)
        {
            try
            {
                var unwrapped = await UnwrapTaskAsync(task).ConfigureAwait(false);
                CompleteSuccess(unwrapped);
            }
            catch (Exception e)
            {
                CompleteError(e);
            }
            finally
            {
                Cleanup();
            }
        }

        if (tool.AsyncFunc != null || tool.IsAsync)
        {
            // Async tools start immediately without queueing behind blocked ThreadPool workers
            // and release their thread as soon as they await.
            async Task RunAsyncTool()
            {
                using var tokenScope = ToolExecutionContext.Push(linkedCts.Token);
                try
                {
                    object? rawResult;
                    if (tool.AsyncFunc != null)
                    {
                        rawResult = await tool.AsyncFunc(args, linkedCts.Token).ConfigureAwait(false);
                    }
                    else if (tool.FuncWithToken != null)
                    {
                        rawResult = tool.FuncWithToken(args, linkedCts.Token);
                        if (rawResult is Task task)
                            rawResult = await UnwrapTaskAsync(task).ConfigureAwait(false);
                    }
                    else
                    {
                        rawResult = tool.Func(args);
                        if (rawResult is Task task)
                            rawResult = await UnwrapTaskAsync(task).ConfigureAwait(false);
                    }

                    CompleteSuccess(rawResult);
                }
                catch (Exception e)
                {
                    CompleteError(e);
                }
                finally
                {
                    Cleanup();
                }
            }

            var workerTask = RunAsyncTool();
            _ = workerTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            // Synchronous tools run on a dedicated background thread (strictly bounded by MaxInFlight)
            // so accepted calls start immediately with no queue wait and stuck sync calls never
            // starve the ASP.NET Core ThreadPool.
            var thread = new Thread(() =>
            {
                Task? unexpectedTask = null;
                using (ToolExecutionContext.Push(linkedCts.Token))
                {
                    try
                    {
                        var rawResult = tool.FuncWithToken != null
                            ? tool.FuncWithToken(args, linkedCts.Token)
                            : tool.Func(args);
                        if (rawResult is Task task)
                            unexpectedTask = task;
                        else
                            CompleteSuccess(rawResult);
                    }
                    catch (Exception e)
                    {
                        CompleteError(e);
                    }
                }

                if (unexpectedTask != null)
                {
                    var cont = ObserveUnexpectedTaskAsync(unexpectedTask);
                    _ = cont.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    Cleanup();
                }
            })
            {
                IsBackground = true,
                Name = "debug-agent-tool",
            };
            thread.Start();
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private static async Task<object> UnwrapTaskAsync(Task task)
    {
        await task.ConfigureAwait(false);
        var taskType = task.GetType();
        if (taskType.IsGenericType)
        {
            var resultProp = taskType.GetProperty("Result");
            return resultProp?.GetValue(task) ?? new { };
        }
        return new { };
    }

    private static bool IsOmitted(Dictionary<string, object> args, string key) =>
        !args.TryGetValue(key, out var value)
        || value == null
        || value is JsonElement { ValueKind: JsonValueKind.Null };

    // "key is required" / "snapshot1_id and snapshot2_id are required"
    private static string RequiredError(List<string> names) => names.Count switch
    {
        1 => $"{names[0]} is required",
        2 => $"{names[0]} and {names[1]} are required",
        _ => $"{string.Join(", ", names.GetRange(0, names.Count - 1))} and {names[^1]} are required",
    };

    // A thrown tool surfaces as TargetInvocationException (reflection) or, for a
    // faulted async tool, AggregateException — report the real cause.
    private static Exception Unwrap(Exception e) => e switch
    {
        TargetInvocationException { InnerException: not null } tie => tie.InnerException!,
        AggregateException { InnerExceptions.Count: 1 } agg => agg.InnerExceptions[0],
        _ => e,
    };

    public List<string> Names()
    {
        lock (_gate) return _tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Auto-discover [DebugTool] methods in the calling assembly. Idempotent per
    /// assembly: a second engine in the same process reuses the definitions already found.
    /// Runs under the registry lock, so when it returns the registry is fully populated
    /// for every caller, however many engines are constructed at once.
    /// </summary>
    public void DiscoverTools(Assembly? assembly = null)
    {
        assembly ??= Assembly.GetCallingAssembly();
        lock (_gate)
        {
            if (!_discovered.Add(assembly)) return;

            foreach (var type in assembly.GetTypes())
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
                {
                    var attr = method.GetCustomAttribute<DebugToolAttribute>();
                    if (attr == null) continue;

                    var parameters = new Dictionary<string, ToolParamInfo>();
                    var methodParams = method.GetParameters();
                    foreach (var p in methodParams)
                    {
                        if (p.ParameterType == typeof(CancellationToken)) continue;
                        var pAttr = p.GetCustomAttribute<ToolParamAttribute>();
                        parameters[p.Name ?? ""] = new ToolParamInfo
                        {
                            Type = MapTypeToSchema(p.ParameterType),
                            Description = pAttr?.Description ?? "",

                            // A parameter with a C# default is never required, whatever the attribute says.
                            Required = (pAttr?.Required ?? true) && !p.HasDefaultValue,
                        };
                    }

                    var isAsync = typeof(Task).IsAssignableFrom(method.ReturnType);
                    var methodRef = method;
                    var typeRef = type;

                    // Create delegate - handles static/instance, sync/async, and optional CancellationToken parameter injection.
                    Func<Dictionary<string, object>, CancellationToken, object> funcWithToken = (args, ct) =>
                    {
                        object? instance = methodRef.IsStatic ? null : Activator.CreateInstance(typeRef);
                        var callArgs = methodParams
                            .Select(p => p.ParameterType == typeof(CancellationToken)
                                ? (object?)ct
                                : args.TryGetValue(p.Name ?? "", out var val) ? ConvertValue(val, p.ParameterType)
                                : p.DefaultValue is DBNull ? (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                                : p.DefaultValue)
                            .ToArray();
                        return methodRef.Invoke(instance, callArgs) ?? new { };
                    };

                    _tools[attr.Name] = new ToolDefinition
                    {
                        Name = attr.Name,
                        Description = attr.Description,
                        Func = args => funcWithToken(args, CancellationToken.None),
                        FuncWithToken = funcWithToken,
                        IsAsync = isAsync,
                        Mutating = attr.Mutating,
                        TimeoutSeconds = attr.TimeoutSeconds,
                        Params = parameters,
                    };
                }
            }

            _version++;
            _cachedSchemas = null;
        }
    }

    private static object? ConvertValue(object val, Type targetType)
    {
        if (val == null) return null;
        if (targetType == typeof(string) && val is JsonElement { ValueKind: not JsonValueKind.String } jeRaw)
            return jeRaw.GetRawText(); // e.g. a JSON array handed to a string parameter (batch tests)
        if (targetType == typeof(string) && val is JsonElement je)
            return je.GetString();
        if (targetType == typeof(int) || targetType == typeof(long))
        {
            if (val is JsonElement jeInt) return jeInt.GetInt32();
            return Convert.ChangeType(val, targetType);
        }
        if (targetType == typeof(double) || targetType == typeof(float) || targetType == typeof(decimal))
        {
            if (val is JsonElement jeNum) return jeNum.GetDouble();
            return Convert.ChangeType(val, targetType);
        }
        if (targetType == typeof(bool))
        {
            if (val is JsonElement jeBool) return jeBool.GetBoolean();
            return Convert.ChangeType(val, targetType);
        }
        if (val is JsonElement jeStr && targetType == typeof(string))
            return jeStr.GetString();
        return Convert.ChangeType(val, targetType);
    }

    private static string MapTypeToSchema(Type t) => t switch
    {
        _ when t == typeof(int) || t == typeof(long) => "integer",
        _ when t == typeof(double) || t == typeof(float) || t == typeof(decimal) => "number",
        _ when t == typeof(bool) => "boolean",
        _ => "string",
    };
}

/// <summary>
/// Global singleton registry.
/// </summary>
public static class GlobalRegistry
{
    /// <summary>Message returned when a mutating tool is refused.</summary>
    public const string ErrMutatingDisabled =
        "disabled: this tool changes state and mutating tools are off (set DEBUG_AGENT_ALLOW_MUTATING_TOOLS=true)";

    private static int _allowMutating;
    private static int _defaultToolTimeoutSeconds = ToolRegistry.DefaultToolTimeoutSeconds;

    public static ToolRegistry Instance { get; } = new();

    /// <summary>Enables or disables mutating tools for the process-wide registry. Off by default.</summary>
    public static void SetAllowMutatingTools(bool allowed) => Volatile.Write(ref _allowMutating, allowed ? 1 : 0);

    /// <summary>Whether mutating tools are currently enabled.</summary>
    public static bool MutatingToolsAllowed => Volatile.Read(ref _allowMutating) == 1;

    /// <summary>Sets the default per-tool timeout in seconds (&lt;= 0 resets to 30).</summary>
    public static void SetDefaultToolTimeoutSeconds(int seconds) =>
        Volatile.Write(ref _defaultToolTimeoutSeconds, seconds > 0 ? seconds : ToolRegistry.DefaultToolTimeoutSeconds);

    /// <summary>Default per-tool timeout in seconds when a tool does not declare its own limit.</summary>
    public static int DefaultToolTimeoutSeconds => Volatile.Read(ref _defaultToolTimeoutSeconds);

    /// <summary>Reports whether an HTTP method is read-only (GET/HEAD/OPTIONS; empty means GET).</summary>
    public static bool IsSafeHttpMethod(string? method) => (method?.Trim() ?? "").ToUpperInvariant() switch
    {
        "" or "GET" or "HEAD" or "OPTIONS" => true,
        _ => false,
    };
}
