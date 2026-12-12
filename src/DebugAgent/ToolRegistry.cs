using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DebugAgents;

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
    public bool IsAsync { get; set; }

    /// <summary>Tool changes state; gated behind <see cref="GlobalRegistry.MutatingToolsAllowed"/>.</summary>
    public bool Mutating { get; set; }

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
    private readonly object _gate = new();
    private readonly Dictionary<string, ToolDefinition> _tools = new();
    private readonly HashSet<Assembly> _discovered = new();
    private long _version;
    private List<object>? _cachedSchemas;
    private long _cachedSchemasVersion = -1;
    private bool _cachedSchemasAllowMutating;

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

    public object Execute(string name, Dictionary<string, object> args)
    {
        if (!_tools.TryGetValue(name, out var tool))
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

        try
        {
            var result = tool.Func(args);

            // Unwrap Task results for async tools
            if (tool.IsAsync && result is Task task)
            {
                task.Wait();
                var resultProp = task.GetType().GetProperty("Result");
                return resultProp?.GetValue(task) ?? new { };
            }

            return result;
        }
        catch (Exception e)
        {
            return new { error = SecretMasker.RedactString(Unwrap(e).Message) };
        }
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
                    foreach (var p in method.GetParameters())
                    {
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

                    // Create delegate - handles both static and instance methods, sync and async
                    Func<Dictionary<string, object>, object> func = args =>
                    {
                        object? instance = methodRef.IsStatic ? null : Activator.CreateInstance(typeRef);
                        var callArgs = methodRef.GetParameters()
                            // An omitted parameter without a default value surfaces as DBNull; pass null instead.
                            .Select(p => args.TryGetValue(p.Name ?? "", out var val) ? ConvertValue(val, p.ParameterType)
                                : p.DefaultValue is DBNull ? (p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                                : p.DefaultValue)
                            .ToArray();
                        return methodRef.Invoke(instance, callArgs) ?? new { };
                    };

                    _tools[attr.Name] = new ToolDefinition
                    {
                        Name = attr.Name,
                        Description = attr.Description,
                        Func = func,
                        IsAsync = isAsync,
                        Mutating = attr.Mutating,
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

    public static ToolRegistry Instance { get; } = new();

    /// <summary>Enables or disables mutating tools for the process-wide registry. Off by default.</summary>
    public static void SetAllowMutatingTools(bool allowed) => Volatile.Write(ref _allowMutating, allowed ? 1 : 0);

    /// <summary>Whether mutating tools are currently enabled.</summary>
    public static bool MutatingToolsAllowed => Volatile.Read(ref _allowMutating) == 1;

    /// <summary>Reports whether an HTTP method is read-only (GET/HEAD/OPTIONS; empty means GET).</summary>
    public static bool IsSafeHttpMethod(string? method) => (method?.Trim() ?? "").ToUpperInvariant() switch
    {
        "" or "GET" or "HEAD" or "OPTIONS" => true,
        _ => false,
    };
}
