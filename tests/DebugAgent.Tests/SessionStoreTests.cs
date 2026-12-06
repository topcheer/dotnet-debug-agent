using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

public class SessionStoreTests
{
    private static DebugEngine NewEngine(Action<AgentConfig> mutate) =>
        new(TestHostFactory.HardeningConfig(mutate));

    private static long Ago(TimeSpan ago) =>
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)ago.TotalMilliseconds;

    [Fact]
    public void SessionCapEvictsLeastRecentlyActive()
    {
        var engine = NewEngine(c => c.MaxSessions = 2);

        var s1 = engine.GetOrCreateSession("s1");
        s1.LastActiveAt = Ago(TimeSpan.FromHours(1)); // make s1 the oldest
        engine.GetOrCreateSession("s2");
        engine.GetOrCreateSession("s3");

        Assert.Equal(2, engine.SessionCount);
        Assert.False(engine.HasSession("s1"), "least-recently-active session s1 was not evicted");
        Assert.True(engine.HasSession("s2"));
        Assert.True(engine.HasSession("s3"));
    }

    [Fact]
    public void SessionCapEvictsByActivityNotByCreationOrder()
    {
        var engine = NewEngine(c => c.MaxSessions = 2);

        engine.GetOrCreateSession("old-but-recent");
        engine.GetOrCreateSession("newer-but-idle").LastActiveAt = Ago(TimeSpan.FromMinutes(30));
        engine.GetOrCreateSession("third");

        Assert.True(engine.HasSession("old-but-recent"));
        Assert.False(engine.HasSession("newer-but-idle"));
    }

    [Fact]
    public void SessionCapUnlimitedWhenZero()
    {
        var engine = NewEngine(c => c.MaxSessions = 0);

        for (var i = 0; i < 5; i++)
        {
            engine.GetOrCreateSession($"s{i}");
        }

        Assert.Equal(5, engine.SessionCount);
    }

    [Fact]
    public void SessionTtlStartsFreshHistory()
    {
        var engine = NewEngine(c => c.SessionTtlSeconds = 1);

        var expired = engine.GetOrCreateSession("t");
        expired.AddMessage(ChatMessage.User("old"));
        expired.LastActiveAt = Ago(TimeSpan.FromSeconds(2));

        var fresh = engine.GetOrCreateSession("t");

        Assert.NotSame(expired, fresh);
        Assert.Empty(fresh.GetMessages());

        // Within the TTL the same session is returned.
        Assert.Same(fresh, engine.GetOrCreateSession("t"));
    }

    [Fact]
    public void SessionTtlDisabledWhenZero()
    {
        var engine = NewEngine(c => c.SessionTtlSeconds = 0);

        var session = engine.GetOrCreateSession("t");
        session.LastActiveAt = Ago(TimeSpan.FromHours(48));

        Assert.Same(session, engine.GetOrCreateSession("t"));
    }

    [Fact]
    public void SessionInheritsMaxHistoryFromConfig()
    {
        var engine = NewEngine(c => c.MaxHistoryMessages = 7);

        Assert.Equal(7, engine.GetOrCreateSession("h").MaxHistory);
    }

    [Fact]
    public void RenewedSessionAfterTtlAlsoInheritsMaxHistory()
    {
        var engine = NewEngine(c =>
        {
            c.SessionTtlSeconds = 1;
            c.MaxHistoryMessages = 9;
        });

        engine.GetOrCreateSession("t").LastActiveAt = Ago(TimeSpan.FromSeconds(5));

        Assert.Equal(9, engine.GetOrCreateSession("t").MaxHistory);
    }

    [Fact]
    public void EmptySessionIdFallsBackToDefault()
    {
        var engine = NewEngine(_ => { });

        var session = engine.GetOrCreateSession("");

        Assert.Equal("default", session.SessionId);
        Assert.Same(session, engine.GetOrCreateSession(null));
    }

    [Fact]
    public void ClearSessionDropsHistoryButKeepsTheSession()
    {
        var engine = NewEngine(_ => { });
        var session = engine.GetOrCreateSession("t");
        session.AddMessage(ChatMessage.User("q"));

        engine.ClearSession("t");

        Assert.Same(session, engine.GetOrCreateSession("t"));
        Assert.Empty(session.GetMessages());
    }
}
