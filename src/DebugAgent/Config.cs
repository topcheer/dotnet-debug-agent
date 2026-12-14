using System.Globalization;
using System.Text.Json.Serialization;

namespace DebugAgents;

/// <summary>
/// Agent configuration. Values can come from code (<see cref="AddDebugAgent(IServiceCollection, AgentConfig?)"/>),
/// from IConfiguration (the "DebugAgent" section) or from environment variables, which always win.
/// </summary>
public class AgentConfig
{
    public bool Enabled { get; set; } = true;
    public string BasePath { get; set; } = "/agent";

    /// <summary>
    /// When non-empty, the UI page and every /api endpoint require this key
    /// (Authorization: Bearer, X-API-Key, or the api_key query parameter).
    /// Empty means no auth (development only). Never serialized.
    /// </summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    /// <summary>
    /// Value for Access-Control-Allow-Origin. When <see cref="ApiKey"/> is set and this is "*",
    /// no CORS headers are emitted (same-origin only).
    /// </summary>
    public string CorsOrigin { get; set; } = "*";

    /// <summary>Session table cap; least-recently-active session is evicted. 0 = unlimited.</summary>
    public int MaxSessions { get; set; } = 200;

    /// <summary>Idle time (seconds) after which a session's history is dropped. 0 = never.</summary>
    public int SessionTtlSeconds { get; set; } = 3600;

    /// <summary>Stored messages per session; oldest whole rounds are dropped. 0 = unlimited.</summary>
    public int MaxHistoryMessages { get; set; } = 100;

    /// <summary>Request body limit in bytes for POST endpoints. 0 = unlimited.</summary>
    public int MaxBodyBytes { get; set; } = 1 << 20;

    /// <summary>POST /api/chat requests per client IP per minute. 0 = unlimited.</summary>
    public int RateLimitPerMinute { get; set; } = 60;

    /// <summary>
    /// Comma- or semicolon-separated IP addresses or CIDRs of additional trusted reverse proxies
    /// (<c>DEBUG_AGENT_TRUSTED_PROXIES</c> / <c>DEBUG_AGENT__TRUSTED_PROXIES</c>). Loopback and
    /// private-network peers are trusted by default; configure this when behind a public proxy.
    /// </summary>
    public string TrustedProxies { get; set; } = "";

    /// <summary>
    /// Opt in to tools with side effects (trigger_gc, set_log_level, clear_cache, and
    /// non-GET/HEAD/OPTIONS requests through test_endpoint / batch_test_endpoints).
    /// Off by default: those tools are hidden from the LLM and refused.
    /// </summary>
    public bool AllowMutatingTools { get; set; }

    /// <summary>
    /// Default per-tool timeout in seconds (<c>DEBUG_AGENT_TOOL_TIMEOUT_SECONDS</c> /
    /// <c>DEBUG_AGENT__TOOL_TIMEOUT_SECONDS</c>). Defaults to 30; tools may declare their own
    /// limit (e.g. <c>take_heap_snapshot</c> = 120s). Values &lt;= 0 fall back to 30.
    /// </summary>
    public int ToolTimeoutSeconds { get; set; } = ToolRegistry.DefaultToolTimeoutSeconds;

    /// <summary>
    /// Character budget for one tool result (<c>DEBUG_AGENT_TOOL_RESULT_MAX_CHARS</c> /
    /// <c>DEBUG_AGENT__TOOL_RESULT_MAX_CHARS</c>, configuration key <c>ToolResultMaxChars</c>). Default 12000.
    /// Unset, empty or not an integer means 12000; integers are clamped to 1000..100000. Results over the
    /// budget are trimmed by shape (arrays, long strings, depth) and always arrive as valid JSON.
    /// </summary>
    public int ToolResultMaxChars { get; set; } = ToolResultFormatter.DefaultBudget;

    /// <summary>
    /// Seconds between flight-recorder samples (DEBUG_AGENT_METRICS_INTERVAL_SECONDS). Default 10;
    /// 0 disables sampling and both metric tools then answer with an error naming the variable;
    /// any other value outside 1..3600 falls back to the default. The last 720 samples are kept.
    /// </summary>
    public int MetricsIntervalSeconds { get; set; } = MetricHistory.DefaultInterval;

    /// <summary>
    /// Opt in to the runtime switch (DEBUG_AGENT_RUNTIME_TOGGLE). Without it the switch is inert and
    /// nothing changes; with it the agent's process-wide gate can be closed and opened while it
    /// runs, from <see cref="EnabledFile"/> or <see cref="RuntimeSwitch"/>. DEBUG_AGENT_ENABLED=false
    /// at start-up stays a hard-off that the switch can never undo.
    /// </summary>
    public bool RuntimeToggle { get; set; }

    /// <summary>
    /// Switch file (DEBUG_AGENT_ENABLED_FILE), polled once per second while <see cref="RuntimeToggle"/>
    /// is on: true/false, 1/0, yes/no, on/off, enabled/disabled. It also decides the initial state.
    /// Empty = no file.
    /// </summary>
    public string EnabledFile { get; set; } = "";

    // Interval between SSE ": ping" heartbeat comments while generating (C1.5). Defaults to 15s;
    // internal so unit tests can shorten it without waiting 15 seconds or changing the public API.
    internal TimeSpan SseHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    public LLMConfig LLM { get; set; } = new();

    public static AgentConfig FromEnvironment()
    {
        var cfg = new AgentConfig().ApplyEnvironment();
        // The parameterless AddDebugAgent() has no IConfiguration to bind, so the LLM
        // settings come from the environment as well: LLM_API_KEY / LLM_BASE_URL /
        // LLM_MODEL, or the README form DEBUG_AGENT__LLM__API_KEY. Without this the
        // documented one-line setup always called the default endpoint with no key.
        cfg.LLM.ApplyEnvironmentOverrides();
        return cfg;
    }

    /// <summary>
    /// Overrides every agent-level setting from the environment. Agent options are read from
    /// DEBUG_AGENT__NAME and DEBUG_AGENT_NAME; Enabled/BasePath also honour the legacy bare names.
    /// </summary>
    internal AgentConfig ApplyEnvironment()
    {
        Enabled = EnvBool("ENABLED", Enabled, legacyPlainName: true);
        BasePath = Env("BASE_PATH", BasePath, legacyPlainName: true);
        ApiKey = Env("API_KEY", ApiKey);
        CorsOrigin = Env("CORS_ORIGIN", CorsOrigin);
        MaxSessions = EnvInt("MAX_SESSIONS", MaxSessions);
        SessionTtlSeconds = EnvInt("SESSION_TTL_SECONDS", SessionTtlSeconds);
        MaxHistoryMessages = EnvInt("MAX_HISTORY", MaxHistoryMessages);
        MaxBodyBytes = EnvInt("MAX_BODY_BYTES", MaxBodyBytes);
        RateLimitPerMinute = EnvInt("RATE_LIMIT", RateLimitPerMinute);
        TrustedProxies = Env("TRUSTED_PROXIES", TrustedProxies);
        AllowMutatingTools = EnvBool("ALLOW_MUTATING_TOOLS", AllowMutatingTools, legacyPlainName: false);
        ToolTimeoutSeconds = NormalizeToolTimeout(EnvInt("TOOL_TIMEOUT_SECONDS", ToolTimeoutSeconds));
        ToolResultMaxChars = ParseToolResultBudget(Env("TOOL_RESULT_MAX_CHARS", ""), ToolResultMaxChars);
        MetricsIntervalSeconds = MetricHistory.NormalizeInterval(EnvInt("METRICS_INTERVAL_SECONDS", MetricsIntervalSeconds));
        RuntimeToggle = EnvBool("RUNTIME_TOGGLE", RuntimeToggle, legacyPlainName: false);
        EnabledFile = Env("ENABLED_FILE", EnabledFile);
        return this;
    }

    private static string Env(string key, string def, bool legacyPlainName = false)
    {
        var value = Environment.GetEnvironmentVariable($"DEBUG_AGENT__{key}")
                    ?? Environment.GetEnvironmentVariable($"DEBUG_AGENT_{key}")
                    ?? (legacyPlainName ? Environment.GetEnvironmentVariable(key) : null);
        return string.IsNullOrEmpty(value) ? def : value;
    }

    // Invalid or negative values fall back to the default.
    internal static int EnvInt(string key, int def)
    {
        var value = Env(key, "");
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : def;
    }

    internal static int NormalizeToolTimeout(int seconds) =>
        seconds > 0 ? seconds : ToolRegistry.DefaultToolTimeoutSeconds;

    /// <summary>
    /// Parses the tool-result budget: unset, empty or not an integer (floats included) keeps
    /// <paramref name="fallback"/> (itself clamped); an integer is clamped to 1000..100000, so 0 and
    /// negatives become 1000. Unlike the timeout, a smaller budget is still usable.
    /// </summary>
    internal static int ParseToolResultBudget(string? raw, int fallback) =>
        ToolResultFormatter.ParseBudget(raw, fallback);

    private static bool EnvBool(string key, bool def, bool legacyPlainName)
    {
        return TryParseBool(Env(key, "", legacyPlainName), out var value) ? value : def;
    }

    /// <summary>
    /// Accepts the same tokens as Go's strconv.ParseBool (1/t/TRUE/0/f/FALSE, any case).
    /// Unrecognised values report false so the caller keeps its default.
    /// </summary>
    internal static bool TryParseBool(string? value, out bool result)
    {
        switch (value?.ToLowerInvariant())
        {
            case "1":
            case "t":
            case "true":
                result = true;
                return true;
            case "0":
            case "f":
            case "false":
                result = false;
                return true;
            default:
                result = false;
                return false;
        }
    }
}

public class LLMConfig
{
    public string BaseUrl { get; set; } = "https://open.bigmodel.cn/api/coding/paas/v4";

    /// <summary>LLM provider key. Never serialized.</summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    public string Model { get; set; } = "glm-5.2";
    public double Temperature { get; set; } = 0.3;
    public int MaxTokens { get; set; } = 4096;
    public int MaxToolRounds { get; set; } = 25;
    public int TimeoutSeconds { get; set; } = 120;
    public int ContextWindowTokens { get; set; } = 100000;
    public int MaxRetries { get; set; } = 3;
    public long RetryBaseDelayMs { get; set; } = 1000;
    public long RetryMaxDelayMs { get; set; } = 30000;

    public static LLMConfig FromEnvironment() => new()
    {
        BaseUrl = Env("LLM_BASE_URL", "https://open.bigmodel.cn/api/coding/paas/v4"),
        ApiKey = Env("LLM_API_KEY", ""),
        Model = Env("LLM_MODEL", "glm-4.6"),
        Temperature = double.Parse(Env("LLM_TEMPERATURE", "0.3"), System.Globalization.CultureInfo.InvariantCulture),
        MaxTokens = int.Parse(Env("LLM_MAX_TOKENS", "4096")),
        MaxToolRounds = int.Parse(Env("LLM_MAX_TOOL_ROUNDS", "25")),
        TimeoutSeconds = int.Parse(Env("LLM_TIMEOUT_SECONDS", "120")),
        ContextWindowTokens = int.Parse(Env("LLM_CONTEXT_WINDOW_TOKENS", "100000")),
        MaxRetries = int.Parse(Env("LLM_MAX_RETRIES", "3")),
    };

    /// <summary>Applies LLM environment overrides (key, model, base URL) on top of bound values.</summary>
    internal void ApplyEnvironmentOverrides()
    {
        var key = Env("LLM_API_KEY", "");
        if (!string.IsNullOrEmpty(key)) ApiKey = key;
        var model = Env("LLM_MODEL", "");
        if (!string.IsNullOrEmpty(model)) Model = model;
        var baseUrl = Env("LLM_BASE_URL", "");
        if (!string.IsNullOrEmpty(baseUrl)) BaseUrl = baseUrl;
    }

    // Accepts the README form DEBUG_AGENT__LLM__API_KEY ("__" as section separator),
    // the legacy DEBUG_AGENT__LLM_API_KEY and the bare LLM_API_KEY, in that order.
    private static string Env(string key, string def) =>
        Environment.GetEnvironmentVariable(NestedEnvName(key)) ??
        Environment.GetEnvironmentVariable($"DEBUG_AGENT__{key}") ??
        Environment.GetEnvironmentVariable(key) ??
        (key == "LLM_API_KEY" ? Environment.GetEnvironmentVariable("OPENAI_API_KEY") : null) ?? def;

    private static string NestedEnvName(string key) =>
        key.StartsWith("LLM_", StringComparison.Ordinal)
            ? $"DEBUG_AGENT__LLM__{key.Substring("LLM_".Length)}"
            : $"DEBUG_AGENT__{key}";
}
