using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

public class ChatSessionTests
{
    private static string Roles(ChatSession session) =>
        string.Concat(session.GetMessages().Select(m => m.Role[..1]));

    [Fact]
    public void HistoryTrimCutsAtUserBoundary()
    {
        var session = new ChatSession("t") { MaxHistory = 4 };

        // user, assistant(tool_calls), tool, user, assistant, tool
        foreach (var message in new[]
                 {
                     ChatMessage.User("q1"),
                     ChatMessage.Assistant("", new List<ToolCallResult> { new() { Id = "1" } }),
                     ChatMessage.Tool("1", "r"),
                     ChatMessage.User("q2"),
                     ChatMessage.Assistant("a"),
                     ChatMessage.Tool("2", "r"),
                 })
        {
            session.AddMessage(message);
        }

        Assert.Equal("uat", Roles(session));
        Assert.Equal("user", session.GetMessages()[0].Role);
        Assert.Equal("q2", session.GetMessages()[0].Content);
        Assert.True(session.GetMessages().Count <= session.MaxHistory);
    }

    [Fact]
    public void HistoryTrimNeverStartsWithAToolResultOrOrphansIt()
    {
        var session = new ChatSession("t") { MaxHistory = 5 };

        // Three rounds of user → assistant(tool_calls) → tool → assistant.
        for (var round = 0; round < 3; round++)
        {
            session.AddMessage(ChatMessage.User($"q{round}"));
            session.AddMessage(ChatMessage.Assistant("", new List<ToolCallResult> { new() { Id = $"c{round}" } }));
            session.AddMessage(ChatMessage.Tool($"c{round}", "r"));
            session.AddMessage(ChatMessage.Assistant($"a{round}"));
        }

        var messages = session.GetMessages();
        Assert.True(messages.Count <= 5);
        Assert.Equal("user", messages[0].Role);
        // Every tool result is still preceded by an assistant tool_call message with the same id.
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role != "tool") continue;
            Assert.Equal("assistant", messages[i - 1].Role);
            Assert.Contains(messages[i - 1].ToolCalls!, tc => tc.Id == messages[i].ToolCallId);
        }
    }

    [Fact]
    public void HistoryTrimKeepsEverythingWhenNoSafeCut()
    {
        var session = new ChatSession("t") { MaxHistory = 2 };

        foreach (var message in new[]
                 {
                     ChatMessage.Assistant("a"), ChatMessage.Tool("1", "r"),
                     ChatMessage.Assistant("b"), ChatMessage.Tool("2", "r"),
                 })
        {
            session.AddMessage(message);
        }

        Assert.Equal(4, session.GetMessages().Count);
    }

    [Fact]
    public void HistoryUnlimitedWhenZero()
    {
        var session = new ChatSession("t") { MaxHistory = 0 };

        for (var i = 0; i < 250; i++)
        {
            session.AddMessage(ChatMessage.User($"m{i}"));
        }

        Assert.Equal(250, session.GetMessages().Count);
    }

    [Fact]
    public void DefaultMaxHistoryIsTheDocumentedDefault()
    {
        Assert.Equal(100, new ChatSession("t").MaxHistory);
    }

    [Fact]
    public void ClearResetsHistoryUsageAndTouchesActivity()
    {
        var session = new ChatSession("t");
        session.AddMessage(ChatMessage.User("q"));
        session.RecordTokenUsage(120, 30);
        session.LastActiveAt = 1;

        session.Clear();

        Assert.Empty(session.GetMessages());
        Assert.Equal(0, session.CurrentContextTokens);
        Assert.Equal(0, session.CumulativeCompletionTokens);
        Assert.True(session.LastActiveAt > 1);
    }
}
