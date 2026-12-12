using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace DebugAgents;

/// <summary>
/// Callback interface for streaming agent responses to the UI.
/// </summary>
public class ChatCallback
{
    public Action<string>? OnContent { get; set; }
    public Action<string>? OnToolStart { get; set; }
    public Action<string, string>? OnToolResult { get; set; }
    public Action? OnComplete { get; set; }
    public Action<string>? OnError { get; set; }
    public Action<int, int, int>? OnContextCompressed { get; set; }
}

/// <summary>
/// Core agent engine: orchestrates LLM calls, tool execution, and context compression.
/// Matches Spring DebugAgentEngine logic exactly.
/// </summary>
public class DebugEngine
{
    private readonly AgentConfig _config;
    private readonly LLMClient _llm;
    private readonly ToolRegistry _tools;
    private readonly ContextCompressor _compressor;
    private readonly ConcurrentDictionary<string, ChatSession> _sessions = new();
    private readonly object _promptLock = new();
    private string? _cachedSystemPrompt;
    private (long Version, bool AllowMutating) _cachedPromptStamp;

    public DebugEngine(AgentConfig? config = null)
        : this(config ?? AgentConfig.FromEnvironment(), GlobalRegistry.Instance, discoverBuiltInTools: true)
    {
    }

    // Internal overload so tests can exercise prompt caching/invalidation against an isolated registry.
    internal DebugEngine(AgentConfig config, ToolRegistry tools, bool discoverBuiltInTools = false)
    {
        _config = config;
        _llm = new LLMClient(_config.LLM);
        _tools = tools;

        if (discoverBuiltInTools)
            _tools.DiscoverTools(typeof(DebugEngine).Assembly);

        // Mutating tools stay hidden and refused unless the operator opted in.
        GlobalRegistry.SetAllowMutatingTools(_config.AllowMutatingTools);
        WarnIfUnauthenticated(_config);

        _compressor = new ContextCompressor(_llm, _config.LLM.ContextWindowTokens, 3);
    }

    private static int _warningEmitted;

    /// <summary>
    /// Emits a one-line startup warning (stderr) when the agent runs without an API key:
    /// anyone who can reach the port can then drive the LLM and every diagnostic tool.
    /// This does not change behaviour — only the operator can decide whether the port is
    /// reachable. Emitted once per process, never on stdout.
    /// </summary>
    private static void WarnIfUnauthenticated(AgentConfig config)
    {
        if (!string.IsNullOrEmpty(config.ApiKey)) return;

        if (Interlocked.CompareExchange(ref _warningEmitted, 1, 0) != 0) return;

        Console.Error.WriteLine(
            "[debug-agent] WARNING: DEBUG_AGENT_API_KEY is not set - the agent UI and API are unauthenticated; "
            + "anyone who can reach this port can drive the LLM and diagnostic tools (safe on localhost only).");
    }

    // Tests re-arm the once-per-process warning.
    internal static void ResetStartupWarningForTests() => Interlocked.Exchange(ref _warningEmitted, 0);

    /// <summary>
    /// Process a user message with streaming output via callback.
    /// </summary>
    public async Task ChatAsync(string userMessage, string sessionId, ChatCallback callback)
    {
        try
        {
            var session = GetOrCreateSession(sessionId);
            session.AddMessage(ChatMessage.User(userMessage));

            await RunToolLoop(session, callback);
        }
        catch (Exception e)
        {
            callback.OnError?.Invoke($"Internal error: {e.Message}");
        }
    }

    /// <summary>
    /// Returns the session for <paramref name="sessionId"/>, replacing it with a fresh one
    /// when it has been idle past <see cref="AgentConfig.SessionTtlSeconds"/>.
    /// </summary>
    internal ChatSession GetOrCreateSession(string? sessionId)
    {
        var id = string.IsNullOrEmpty(sessionId) ? "default" : sessionId;

        if (_sessions.TryGetValue(id, out var existing))
        {
            if (!IsSessionExpired(existing)) return existing;

            // Idle beyond the TTL: drop the stale history and start over.
            var renewed = NewSession(id);
            _sessions[id] = renewed;
            return renewed;
        }

        var session = _sessions.GetOrAdd(id, NewSession);
        EvictOverflowSessions();
        return session;
    }

    private ChatSession NewSession(string sessionId) => new(sessionId)
    {
        MaxHistory = _config.MaxHistoryMessages,
    };

    internal bool IsSessionExpired(ChatSession session)
    {
        var ttlSeconds = _config.SessionTtlSeconds;
        return ttlSeconds > 0
               && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - session.LastActiveAt > ttlSeconds * 1000L;
    }

    /// <summary>Keeps the session table within MaxSessions by dropping the least-recently-active session. 0 disables the cap.</summary>
    internal void EvictOverflowSessions()
    {
        var max = _config.MaxSessions;
        if (max <= 0) return;

        string? oldestId = null;
        var oldestActive = long.MaxValue;
        var count = 0;
        foreach (var pair in _sessions)
        {
            count++;
            if (pair.Value.LastActiveAt < oldestActive)
            {
                oldestActive = pair.Value.LastActiveAt;
                oldestId = pair.Key;
            }
        }

        if (count > max && oldestId != null)
        {
            _sessions.TryRemove(oldestId, out _);
        }
    }

    internal int SessionCount => _sessions.Count;

    internal bool HasSession(string sessionId) => _sessions.ContainsKey(sessionId);

    public void ClearSession(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
            session.Clear();
    }

    private async Task RunToolLoop(ChatSession session, ChatCallback callback)
    {
        int maxRounds = _config.LLM.MaxToolRounds;
        var systemPrompt = SystemPrompt;
        var toolSchemas = _tools.AllSchemas();

        for (int round = 0; round < maxRounds; round++)
        {
            // Check if context compression is needed
            if (round > 0 && _compressor.NeedsCompression(session.CurrentContextTokens))
            {
                var result = await _compressor.CompressAsync(session);
                if (result != null)
                {
                    callback.OnContent?.Invoke($"\n\n> [Context auto-compressed: {result.OriginalTokens} → ~{result.CompressedTokens} tokens ({result.Strategy})]\n\n");
                    callback.OnContextCompressed?.Invoke(result.OriginalTokens, result.CompressedTokens, result.RemovedRounds);
                }
            }

            // Build the request
            var messages = new List<object>();
            messages.Add(new { role = "system", content = systemPrompt });
            foreach (var msg in session.GetMessages())
                messages.Add(msg.ToApiObject());

            var contentBuilder = new StringBuilder();
            List<ToolCallResult>? toolCalls = null;
            string? finishReason = null;
            bool hadError = false;

            await _llm.StreamChatAsync(
                messages,
                toolSchemas,
                "auto",
                chunk =>
                {
                    contentBuilder.Append(chunk);
                    callback.OnContent?.Invoke(chunk);
                },
                (calls, fr) =>
                {
                    toolCalls = calls;
                    finishReason = fr;
                },
                error =>
                {
                    hadError = true;
                    callback.OnError?.Invoke($"LLM API error: {error.Message}");
                }
            );

            if (hadError) return;

            if (toolCalls == null || toolCalls.Count == 0)
            {
                var content = contentBuilder.ToString();

                // If empty content after tool calls, ask the LLM to summarize
                if (string.IsNullOrEmpty(content) && round > 0)
                {
                    session.AddMessage(ChatMessage.Assistant(""));
                    session.AddMessage(ChatMessage.User("Based on the tool results above, please provide a clear analysis and summary."));
                    continue;
                }

                // No tool calls — final answer
                session.AddMessage(ChatMessage.Assistant(content));
                callback.OnComplete?.Invoke();
                return;
            }

            // LLM wants tools
            session.AddMessage(ChatMessage.Assistant(contentBuilder.ToString(), toolCalls));

            // Execute each tool call
            foreach (var tc in toolCalls)
            {
                var toolName = tc.Name ?? "";
                var arguments = tc.Arguments ?? "";

                callback.OnToolStart?.Invoke(toolName);

                try
                {
                    var args = string.IsNullOrEmpty(arguments)
                        ? new Dictionary<string, object>()
                        : JsonSerializer.Deserialize<Dictionary<string, object>>(arguments) ?? new();
                    var result = _tools.Execute(toolName, args);
                    var jsonResult = SecretMasker.RedactJson(JsonSerializer.Serialize(result));
                    // Truncate very long results
                    if (jsonResult.Length > 8000)
                        jsonResult = jsonResult.Substring(0, 8000) + $"\n... (truncated, total {jsonResult.Length} chars)";

                    callback.OnToolResult?.Invoke(toolName, jsonResult);
                    session.AddMessage(ChatMessage.Tool(tc.Id, jsonResult));
                }
                catch (Exception e)
                {
                    var errorResult = JsonSerializer.Serialize(new { error = SecretMasker.RedactString(e.Message) });
                    callback.OnToolResult?.Invoke(toolName, errorResult);
                    session.AddMessage(ChatMessage.Tool(tc.Id, errorResult));
                }
            }
        }

        // Reached max rounds — force final summary with tool_choice=none
        var finalMessages = new List<object>();
        finalMessages.Add(new { role = "system", content = systemPrompt });
        foreach (var msg in session.GetMessages())
            finalMessages.Add(msg.ToApiObject());
        finalMessages.Add(new
        {
            role = "system",
            content = "You have reached the maximum number of tool-calling rounds. "
                    + "Based on all the diagnostic data you have gathered so far, "
                    + "provide a comprehensive analysis and actionable recommendations NOW. "
                    + "Do not attempt to call more tools."
        });

        await _llm.StreamChatAsync(
            finalMessages,
            new List<object>(),
            "none",
            chunk => callback.OnContent?.Invoke(chunk),
            (_, _) => callback.OnComplete?.Invoke(),
            error =>
            {
                callback.OnContent?.Invoke("\n\n*I've gathered diagnostic data from multiple tools "
                    + "but reached the analysis limit. Please ask a more specific question "
                    + "about a particular component for deeper analysis.*");
                callback.OnComplete?.Invoke();
            }
        );
    }

    // Internal so tests can check prompt caching, stability, and offered-tool alignment.
    internal string SystemPrompt
    {
        get
        {
            var stamp = _tools.CacheStamp;
            lock (_promptLock)
            {
                if (_cachedSystemPrompt != null && _cachedPromptStamp == stamp)
                    return _cachedSystemPrompt;

                _cachedSystemPrompt = BuildSystemPrompt();
                _cachedPromptStamp = stamp;
                return _cachedSystemPrompt;
            }
        }
    }

    private string BuildSystemPrompt()
    {
        var offered = _tools.OfferedNames();
        var categories = offered
            .Select(ExtractCategory)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
        var categoryList = categories.Count > 0 ? string.Join(", ", categories) : "none";

        return $"""
            You are an expert ASP.NET Core debugging assistant.
            You are running INSIDE the developer's application and have direct access
            to its runtime state through diagnostic tools.

            ## Your Capabilities
            You have {offered.Count} tools available across {categories.Count} diagnostic categories ({categoryList}). Refer to the tool definitions attached to this request for exact tool names, descriptions, and parameters.

            ## Workflow
            1. Understand the developer's problem description
            2. Proactively call the most relevant tools to gather diagnostic data — DO NOT just ask questions
            3. Analyze the collected data to identify root causes
            4. Provide clear, actionable solutions with data evidence

            ## Guidelines
            - Be proactive: gather data with tools before answering
            - Always present data in a readable format (tables, bullet points)
            - Respond in the same language the developer uses (Chinese/English/etc.)
            - When you find a problem, explain the root cause and give concrete fix suggestions
            - You can call multiple tools in parallel if they are independent
            """;
    }

    private static string ExtractCategory(string toolName)
    {
        var parts = toolName.Split('_');
        var keyword = parts.Length >= 2 ? parts[1] : (parts.Length > 0 ? parts[0] : "");
        return keyword switch
        {
            "heap" or "memory" or "gc" or "leak" => "Memory & GC",
            "snapshot" or "compare" => "Snapshots",
            "thread" or "lock" or "deadlock" or "contention" => "Threading",
            "health" => "Health Checks",
            "error" => "Error Tracking",
            "config" or "env" => "Configuration",
            "cache" => "Cache",
            "http" or "outbound" or "request" => "HTTP",
            "ef" or "db" or "migration" => "Database",
            "redis" => "Redis",
            "ws" or "websocket" => "WebSocket",
            "cpu" or "profile" => "Profiling",
            "feature" or "flag" => "Feature Flags",
            "test" or "endpoint" => "Endpoint Testing",
            "pool" or "connection" => "Connection Pool",
            "metric" or "counter" => "Metrics",
            "build" or "deployment" or "version" => "Build & Deployment",
            "service" or "registered" => "Service Registry",
            "log" => "Logging",
            "fd" or "handle" => "File Handles",
            "security" or "auth" or "cors" => "Security",
            "background" => "Background Services",
            "module" or "loaded" => "Modules",
            _ => "Runtime",
        };
    }
}
