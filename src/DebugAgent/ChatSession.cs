using System.Collections.Concurrent;
using System.Text.Json;

namespace DebugAgents;

/// <summary>
/// Represents a chat message in the conversation history.
/// Maps to OpenAI message format: role + content + optional tool_calls + tool_call_id.
/// </summary>
public class ChatMessage
{
    public string Role { get; set; } = "";
    public string? Content { get; set; }
    public List<ToolCallInfo>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }

    public static ChatMessage System(string content) => new() { Role = "system", Content = content };
    public static ChatMessage User(string content) => new() { Role = "user", Content = content };
    public static ChatMessage Assistant(string content, List<ToolCallResult>? toolCalls = null)
    {
        var msg = new ChatMessage { Role = "assistant", Content = content };
        if (toolCalls != null && toolCalls.Count > 0)
        {
            msg.ToolCalls = toolCalls.Select(tc => new ToolCallInfo
            {
                Id = tc.Id,
                Type = "function",
                Function = new ToolCallFunction { Name = tc.Name ?? "", Arguments = tc.Arguments ?? "" }
            }).ToList();
        }
        return msg;
    }
    public static ChatMessage Tool(string toolCallId, string content) => new()
    {
        Role = "tool",
        ToolCallId = toolCallId,
        Content = content,
    };

    /// <summary>
    /// Convert to OpenAI API message object.
    /// </summary>
    public object ToApiObject()
    {
        if (Role == "tool")
            return new { role = "tool", tool_call_id = ToolCallId, content = Content ?? "" };

        if (ToolCalls != null && ToolCalls.Count > 0)
        {
            return new
            {
                role = Role,
                content = string.IsNullOrEmpty(Content) ? null : Content,
                tool_calls = ToolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new { name = tc.Function?.Name ?? "", arguments = tc.Function?.Arguments ?? "" }
                }),
            };
        }

        return new { role = Role, content = Content ?? "" };
    }
}

public class ToolCallInfo
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "function";
    public ToolCallFunction? Function { get; set; }
}

public class ToolCallFunction
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

/// <summary>
/// Manages conversation sessions in memory.
/// Tracks cumulative token usage for context compression decisions.
/// </summary>
public class ChatSession
{
    public string SessionId { get; }
    public long CreatedAt { get; }

    /// <summary>Wall-clock (Unix ms) of the last activity; drives TTL expiry and LRU eviction.</summary>
    public long LastActiveAt { get; internal set; }

    /// <summary>
    /// Caps the stored message count; 0 means unlimited. Oldest whole rounds are dropped,
    /// and a tool result is never separated from its assistant tool_call message.
    /// </summary>
    public int MaxHistory { get; set; } = 100;

    private readonly List<ChatMessage> _messages = new();
    public int CumulativePromptTokens { get; private set; }
    public int CumulativeCompletionTokens { get; private set; }

    public ChatSession(string sessionId)
    {
        SessionId = sessionId;
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        LastActiveAt = CreatedAt;
    }

    public List<ChatMessage> GetMessages() => new(_messages);

    public void AddMessage(ChatMessage msg)
    {
        _messages.Add(msg);
        TrimHistory();
        LastActiveAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public void ReplaceMessages(List<ChatMessage> newMessages)
    {
        _messages.Clear();
        _messages.AddRange(newMessages);
        LastActiveAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public void RecordTokenUsage(int? promptTokens, int? completionTokens)
    {
        if (promptTokens.HasValue) CumulativePromptTokens = promptTokens.Value;
        if (completionTokens.HasValue) CumulativeCompletionTokens += completionTokens.Value;
    }

    public int CurrentContextTokens => CumulativePromptTokens;

    /// <summary>
    /// Drops the oldest whole rounds until the message count is within <see cref="MaxHistory"/>.
    /// Cuts only happen at a `user` message boundary so the remaining history never starts
    /// with an assistant tool_call or an orphaned tool result (which the LLM API rejects).
    /// If no safe cut point exists the history is left untouched.
    /// </summary>
    internal void TrimHistory()
    {
        if (MaxHistory <= 0 || _messages.Count <= MaxHistory) return;

        while (_messages.Count > MaxHistory)
        {
            var cut = -1;
            for (var i = 1; i < _messages.Count; i++)
            {
                if (_messages[i].Role == "user")
                {
                    cut = i;
                    break;
                }
            }

            if (cut < 0) return;
            _messages.RemoveRange(0, cut);
        }
    }

    public void Clear()
    {
        _messages.Clear();
        CumulativePromptTokens = 0;
        CumulativeCompletionTokens = 0;
        LastActiveAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
