using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DebugAgents;

public static class DebugAgentExtensions
{
    /// <summary>
    /// Add the Debug Agent to ASP.NET Core services.
    /// </summary>
    public static IServiceCollection AddDebugAgent(this IServiceCollection services, AgentConfig? config = null)
    {
        var cfg = config ?? AgentConfig.FromEnvironment();
        services.AddSingleton(cfg);
        // The runtime switch is process-wide and opt-in. A hard-off agent (Enabled=false) never
        // configures it, so nothing inside the process can switch that agent on.
        if (cfg.Enabled) RuntimeSwitch.Configure(cfg);
        services.AddSingleton<RuntimeSwitchAccessor>();
        services.AddSingleton<DebugEngine>();
        services.AddSingleton<InMemoryLoggerProvider>();
        // Flight recorder: samples process metrics from host start and stops on shutdown.
        services.AddHostedService<MetricSamplerService>();
        ServiceDescriptorCache.Capture(services);
        return services;
    }

    /// <summary>
    /// Add the Debug Agent using IConfiguration (binds the "DebugAgent" section of appsettings.json).
    /// Environment variables always override appsettings values.
    /// </summary>
    public static IServiceCollection AddDebugAgent(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("DebugAgent");
        var cfg = new AgentConfig
        {
            // JSON false binds as "False", so compare by value, not by string.
            Enabled = AgentConfig.TryParseBool(section["Enabled"], out var enabled) ? enabled : true,
            BasePath = section["BasePath"] ?? "/agent",
            ApiKey = Setting("ApiKey") ?? "",
            CorsOrigin = Setting("CorsOrigin") ?? "*",
            MaxSessions = IntSetting("MaxSessions", 200),
            SessionTtlSeconds = IntSetting("SessionTtlSeconds", 3600),
            MaxHistoryMessages = IntSetting("MaxHistoryMessages", 100),
            MaxBodyBytes = IntSetting("MaxBodyBytes", 1 << 20),
            RateLimitPerMinute = IntSetting("RateLimitPerMinute", 60),
            TrustedProxies = Setting("TrustedProxies") ?? "",
            MetricsIntervalSeconds = MetricHistory.NormalizeInterval(IntSetting("MetricsIntervalSeconds", MetricHistory.DefaultInterval)),
            RuntimeToggle = AgentConfig.TryParseBool(section["RuntimeToggle"], out var runtimeToggle) && runtimeToggle,
            EnabledFile = Setting("EnabledFile") ?? "",
            AllowMutatingTools = AgentConfig.TryParseBool(section["AllowMutatingTools"], out var allowMutating) && allowMutating,
            ToolTimeoutSeconds = AgentConfig.NormalizeToolTimeout(IntSetting("ToolTimeoutSeconds", ToolRegistry.DefaultToolTimeoutSeconds)),
            ToolResultMaxChars = AgentConfig.ParseToolResultBudget(Setting("ToolResultMaxChars"), ToolResultFormatter.DefaultBudget),
            LLM = new LLMConfig
            {
                BaseUrl = section["Llm:BaseUrl"] ?? "https://open.bigmodel.cn/api/coding/paas/v4",
                ApiKey = section["Llm:ApiKey"] ?? "",
                Model = section["Llm:Model"] ?? "glm-5.2",
                Temperature = double.TryParse(section["Llm:Temperature"], out var t) ? t : 0.3,
                MaxTokens = int.TryParse(section["Llm:MaxTokens"], out var mt) ? mt : 4096,
                MaxToolRounds = int.TryParse(section["Llm:MaxToolRounds"], out var mr) ? mr : 25,
                TimeoutSeconds = int.TryParse(section["Llm:TimeoutSeconds"], out var ts) ? ts : 120,
                ContextWindowTokens = int.TryParse(section["Llm:ContextWindowTokens"], out var cw) ? cw : 100000,
                MaxRetries = int.TryParse(section["Llm:MaxRetries"], out var retry) ? retry : 3,
            }
        };

        cfg.ApplyEnvironment();
        cfg.LLM.ApplyEnvironmentOverrides();

        return services.AddDebugAgent(cfg);

        string? Setting(string key) => string.IsNullOrEmpty(section[key]) ? null : section[key];

        // Invalid or negative values fall back to the default.
        int IntSetting(string key, int def) =>
            int.TryParse(section[key], out var n) && n >= 0 ? n : def;
    }

    internal static readonly TimeSpan DefaultSseHeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Map the Debug Agent endpoints under <paramref name="basePath"/> (defaults to <see cref="AgentConfig.BasePath"/>).
    /// <paramref name="basePath"/> only configures the ASP.NET Core routes; the embedded chat page
    /// (<see cref="ChatPage.Html"/>) reads its base path directly from the browser via <c>window.location.pathname</c>.
    /// Nothing is mapped when <see cref="AgentConfig.Enabled"/> is false, so every agent route answers 404.
    /// With <see cref="AgentConfig.RuntimeToggle"/> the routes stay mapped and <see cref="RuntimeSwitch.Enabled"/>
    /// closes the gate instead: a closed gate answers 404 first, before CORS, auth and the rate limiter.
    /// SSE events: content, tool_start, tool_result, done, error, context_compressed
    /// </summary>
    public static WebApplication MapDebugAgent(this WebApplication app, string? basePath = null)
    {
        AgentContext.Initialize(app);

        var cfg = app.Services.GetRequiredService<AgentConfig>();
        if (!cfg.Enabled)
        {
            return app;
        }

        var path = NormalizeBasePath(basePath ?? cfg.BasePath);
        var engine = app.Services.GetRequiredService<DebugEngine>();
        var limiter = new RateLimiter(cfg.RateLimitPerMinute);
        var trustedProxies = TrustedProxyList.Parse(cfg.TrustedProxies);

        // CORS + auth gate — applies to the UI and every route under the base path.
        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments(path))
            {
                await next();
                return;
            }

            // Runtime switch, first: a closed gate answers 404 (status only, no body) before
            // CORS, auth, preflight and the rate limiter, so nothing of the agent is visible.
            if (!RuntimeSwitch.Enabled)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            ApplyCors(ctx.Response, cfg);

            // Preflight never requires auth: browsers send no custom headers here.
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            if (!RequestGuard.IsAuthorized(ctx.Request, cfg.ApiKey))
            {
                await WriteJsonAsync(ctx, StatusCodes.Status401Unauthorized, new { error = "unauthorized" });
                return;
            }

            await next();
        });

        // Chat UI
        app.MapGet(path, () => Results.Text(ChatPage.Html, "text/html"));

        // SSE streaming chat endpoint:
        // method → rate limit → body limit/parse → engine
        app.MapPost($"{path}/api/chat", async (HttpContext ctx) =>
        {
            if (!limiter.Allow(RequestGuard.ClientIp(ctx.Request, trustedProxies)))
            {
                await WriteJsonAsync(ctx, StatusCodes.Status429TooManyRequests, new { error = "rate limit exceeded, retry later" });
                return;
            }

            var (ok, body) = await RequestGuard.ReadBodyAsync(ctx, cfg.MaxBodyBytes);
            if (!ok)
            {
                await WriteJsonAsync(ctx, StatusCodes.Status413PayloadTooLarge, new { error = "request body too large" });
                return;
            }

            if (!TryParseBody(body, out var message, out var sid))
            {
                await WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, new { error = "invalid JSON body" });
                return;
            }

            sid = string.IsNullOrEmpty(sid) ? NewSessionId() : sid;

            if (ctx.RequestAborted.IsCancellationRequested)
                return;

            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            // One cancel flag per request (C1.4): fires when the client disconnects (RequestAborted)
            // or when any SSE write — including the 15s heartbeat — fails (C1.5).
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            using var heartbeatStopCts = CancellationTokenSource.CreateLinkedTokenSource(requestCts.Token);
            var responseClosed = 0;

            void CancelRequest()
            {
                try { requestCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            bool IsCancelled()
            {
                try { return Volatile.Read(ref responseClosed) != 0 || requestCts.IsCancellationRequested; }
                catch (ObjectDisposedException) { return true; }
            }

            try
            {
                await ctx.Response.StartAsync(requestCts.Token).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(requestCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                CancelRequest();
                return;
            }

            var sseGate = new object();
            var sseChain = Task.CompletedTask;

            Task EnqueueSse(string payload)
            {
                if (IsCancelled())
                    return Task.CompletedTask;

                var bytes = Encoding.UTF8.GetBytes(payload);
                lock (sseGate)
                {
                    if (IsCancelled())
                        return Task.CompletedTask;

                    sseChain = sseChain.ContinueWith(
                        async _ =>
                        {
                            if (IsCancelled())
                                return;
                            try
                            {
                                await ctx.Response.Body.WriteAsync(bytes, requestCts.Token).ConfigureAwait(false);
                                await ctx.Response.Body.FlushAsync(requestCts.Token).ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                // Handle post-disconnect write exceptions so async callbacks never go
                                // unobserved, and mark this request cancelled (C1.4 / C1.5).
                                CancelRequest();
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default).Unwrap();
                    return sseChain;
                }
            }

            void SendSse(string payload) => _ = EnqueueSse(payload);

            var callback = new ChatCallback
            {
                OnContent = chunk =>
                {
                    // JSON-encode so newlines survive SSE transport
                    var encoded = JsonSerializer.Serialize(chunk);
                    SendSse($"event: content\ndata: {encoded}\n\n");
                },
                OnToolStart = toolName => SendSse($"event: tool_start\ndata: {toolName}\n\n"),
                OnToolResult = (toolName, result) => SendSse($"event: tool_result\ndata: {toolName}: {result}\n\n"),
                OnContextCompressed = (orig, comp, rounds) =>
                {
                    var msg = JsonSerializer.Serialize(new { originalTokens = orig, compressedTokens = comp, removedRounds = rounds });
                    SendSse($"event: context_compressed\ndata: {msg}\n\n");
                },
                OnError = msg => SendSse($"event: error\ndata: {msg}\n\n"),
                OnComplete = () => SendSse("event: done\ndata: \n\n"),
            };

            var heartbeatInterval = cfg.SseHeartbeatInterval > TimeSpan.Zero
                ? cfg.SseHeartbeatInterval
                : DefaultSseHeartbeatInterval;

            async Task RunHeartbeatAsync()
            {
                try
                {
                    using var timer = new PeriodicTimer(heartbeatInterval);
                    while (await timer.WaitForNextTickAsync(heartbeatStopCts.Token).ConfigureAwait(false))
                    {
                        await EnqueueSse(": ping\n\n").ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Normal request completion or client disconnect.
                }
                catch (Exception)
                {
                    CancelRequest();
                }
            }

            var heartbeatTask = RunHeartbeatAsync();
            try
            {
                await engine.ChatAsync(message, sid, callback, requestCts.Token).ConfigureAwait(false);
            }
            finally
            {
                try { heartbeatStopCts.Cancel(); }
                catch (ObjectDisposedException) { }
                await heartbeatTask.ConfigureAwait(false);

                Task drain;
                lock (sseGate) drain = sseChain;
                await drain.ConfigureAwait(false);

                Volatile.Write(ref responseClosed, 1);
            }
        });

        // Clear conversation
        app.MapPost($"{path}/api/clear", async (HttpContext ctx) =>
        {
            var (ok, body) = await RequestGuard.ReadBodyAsync(ctx, cfg.MaxBodyBytes);
            if (!ok)
            {
                await WriteJsonAsync(ctx, StatusCodes.Status413PayloadTooLarge, new { error = "request body too large" });
                return;
            }

            if (!TryParseBody(body, out _, out var sid))
            {
                await WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, new { error = "invalid JSON body" });
                return;
            }

            if (!string.IsNullOrEmpty(sid))
                engine.ClearSession(sid);

            await WriteJsonAsync(ctx, StatusCodes.Status200OK, new { status = "cleared" });
        });

        // Health
        app.MapGet($"{path}/api/health", (HttpContext ctx) =>
            WriteJsonAsync(ctx, StatusCodes.Status200OK, new { status = "ok", agent = "dotnet-debug-agent" }));

        // Tools listing
        app.MapGet($"{path}/api/tools", (HttpContext ctx) =>
            WriteJsonAsync(ctx, StatusCodes.Status200OK, new { tools = GlobalRegistry.Instance.AllSchemas() }));

        return app;
    }

    private static string NormalizeBasePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/agent";
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static string NewSessionId() => $"session-{Guid.NewGuid():N}";

    // Mirrors the Go decoder: malformed JSON, a non-object body or a wrongly typed
    // field all fail, so the caller answers 400.
    private static bool TryParseBody(string body, out string message, out string? sessionId)
    {
        message = "";
        sessionId = null;
        if (!RequestGuard.TryParseJsonObject(body, out var json)) return false;
        if (!RequestGuard.TryReadString(json, "message", out var parsedMessage)) return false;
        message = parsedMessage ?? "";
        return RequestGuard.TryReadString(json, "sessionId", out sessionId);
    }

    /// <summary>
    /// Applies the configured CORS policy. With auth enabled and the default wildcard origin,
    /// no CORS headers are emitted (same-origin only), because a wildcard origin must never be
    /// combined with a bearer-protected endpoint.
    /// </summary>
    internal static void ApplyCors(HttpResponse response, AgentConfig cfg)
    {
        var origin = string.IsNullOrEmpty(cfg.CorsOrigin) ? "*" : cfg.CorsOrigin;
        if (!string.IsNullOrEmpty(cfg.ApiKey) && origin == "*")
        {
            return;
        }

        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
        response.Headers.AccessControlAllowHeaders = "Content-Type, Authorization, X-API-Key";
        if (origin != "*")
        {
            response.Headers.Append("Vary", "Origin");
        }
    }

    private static async Task WriteJsonAsync(HttpContext ctx, int statusCode, object value)
    {
        ctx.Response.ContentType = "application/json";
        ctx.Response.StatusCode = statusCode;
        // Serialize first, then write raw UTF-8 bytes: Response.WriteAsync(string)
        // takes a text-writer path that requires PipeWriter.UnflushedBytes, which
        // older TestHost implementations lack when run on a newer runtime.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes);
    }
}

/// <summary>
/// Request-level guards shared by the agent endpoints: authentication, client IP
/// resolution, bounded body reads and JSON parsing.
/// </summary>
internal static class RequestGuard
{
    /// <summary>
    /// Reports whether the request carries the configured API key (X-API-Key header,
    /// Authorization: Bearer header, or api_key query parameter). An empty configured key
    /// disables auth entirely. The comparison is constant-time.
    /// </summary>
    public static bool IsAuthorized(HttpRequest request, string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey)) return true;

        var presented = request.Headers["X-API-Key"].ToString();
        if (string.IsNullOrEmpty(presented))
        {
            var auth = request.Headers.Authorization.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                presented = auth.Substring("Bearer ".Length).Trim();
            }
        }

        if (string.IsNullOrEmpty(presented))
        {
            presented = request.Query["api_key"].ToString();
        }

        if (string.IsNullOrEmpty(presented)) return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(apiKey));
    }

    /// <summary>
    /// Client IP for rate limiting; delegates to <see cref="ClientIpResolver.Resolve(HttpRequest, TrustedProxyList?)"/>.
    /// </summary>
    public static string ClientIp(HttpRequest request, TrustedProxyList? trustedProxies = null) =>
        ClientIpResolver.Resolve(request, trustedProxies);

    /// <summary>
    /// Reads the request body up to <paramref name="maxBytes"/> (0 = unlimited), never
    /// buffering more than one chunk past the limit. Returns false when the body exceeds
    /// the limit, so the caller can answer 413.
    /// </summary>
    public static async Task<(bool Ok, string Body)> ReadBodyAsync(HttpContext ctx, long maxBytes)
    {
        // Fast reject on the declared length before reading anything.
        if (maxBytes > 0 && ctx.Request.ContentLength > maxBytes) return (false, "");

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(chunk.AsMemory(0, ReadSize(chunk.Length, maxBytes, buffer.Length)))) > 0)
        {
            if (maxBytes > 0 && buffer.Length + read > maxBytes) return (false, "");
            buffer.Write(chunk, 0, read);
        }

        return (true, Encoding.UTF8.GetString(buffer.ToArray()));

        // One byte past the limit is enough to detect an oversized body.
        static int ReadSize(int capacity, long maxBytes, long buffered) =>
            (int)Math.Min(capacity, maxBytes > 0 ? maxBytes - buffered + 1 : capacity);
    }

    /// <summary>Parses a JSON object body. Anything else (malformed, non-object) fails.</summary>
    public static bool TryParseJsonObject(string body, out JsonElement root)
    {
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(body.TrimStart('\uFEFF'));
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }

        return root.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    /// Reads a string property (null when absent or JSON null). Returns false when the
    /// property is present with a non-string value.
    /// </summary>
    public static bool TryReadString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString();
        return true;
    }
}

/// <summary>
/// Fixed 1-minute window rate limiter keyed by client IP. The table is reset when it
/// exceeds <see cref="MaxTrackedClients"/> entries to bound memory under address spraying.
/// </summary>
internal sealed class RateLimiter
{
    internal const int WindowMs = 60_000;

    private readonly int _limit;
    private readonly int _maxTracked;
    private readonly Func<long> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, (long WindowStartMs, int Count)> _hits = new();

    public RateLimiter(int perMinute, int maxTrackedClients = 10000, Func<long>? clock = null)
    {
        _limit = perMinute;
        _maxTracked = maxTrackedClients;
        _now = clock ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Configured limit; 0 disables limiting.</summary>
    public int Limit => _limit;

    public bool Allow(string clientIp)
    {
        if (_limit <= 0) return true;

        var now = _now();
        lock (_gate)
        {
            // Bound memory: reset the table if an attacker sprays source addresses.
            if (_hits.Count > _maxTracked)
            {
                _hits.Clear();
            }

            if (!_hits.TryGetValue(clientIp, out var window) || now - window.WindowStartMs >= WindowMs)
            {
                _hits[clientIp] = (now, 1);
                return true;
            }

            window.Count++;
            _hits[clientIp] = window;
            return window.Count <= _limit;
        }
    }

    internal int TrackedClients
    {
        get
        {
            lock (_gate) return _hits.Count;
        }
    }
}
