using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

public class RateLimiterTests
{
    private long _now;
    private RateLimiter New(int limit, int maxTracked = 10000) => new(limit, maxTracked, () => _now);

    [Fact]
    public void FixedWindowAllowsUpToTheLimitThenRejects()
    {
        var limiter = New(2);

        Assert.True(limiter.Allow("1.1.1.1"));
        Assert.True(limiter.Allow("1.1.1.1"));
        Assert.False(limiter.Allow("1.1.1.1"));
        Assert.False(limiter.Allow("1.1.1.1"));
    }

    [Fact]
    public void WindowStartsOverAfterAMinute()
    {
        var limiter = New(1);
        _now = 1_000_000;

        Assert.True(limiter.Allow("ip"));
        Assert.False(limiter.Allow("ip"));

        _now += RateLimiter.WindowMs - 1;
        Assert.False(limiter.Allow("ip"), "still inside the window");

        _now += 1;
        Assert.True(limiter.Allow("ip"), "a new window resets the budget");
    }

    [Fact]
    public void ClientsAreCountedIndependently()
    {
        var limiter = New(1);

        Assert.True(limiter.Allow("a"));
        Assert.True(limiter.Allow("b"));
        Assert.False(limiter.Allow("a"));
        Assert.True(limiter.Allow("c"));
    }

    [Fact]
    public void ZeroOrNegativeLimitIsUnlimited()
    {
        var limiter = New(0);
        for (var i = 0; i < 1000; i++) Assert.True(limiter.Allow("ip"));
        Assert.Equal(0, limiter.TrackedClients);

        Assert.True(new RateLimiter(-1).Allow("ip"));
    }

    [Fact]
    public void TableResetsWhenItGrowsPastTheCap()
    {
        var limiter = New(1, maxTracked: 3);

        // At exactly the cap the table is kept: an exhausted client stays limited.
        for (var i = 0; i < 3; i++) limiter.Allow("ip" + i);
        Assert.Equal(3, limiter.TrackedClients);
        Assert.False(limiter.Allow("ip0"), "exhausted client is still limited while the table is within the cap");

        limiter.Allow("ip3");
        Assert.Equal(4, limiter.TrackedClients);

        // The next call sees more entries than the cap and clears the table first.
        Assert.True(limiter.Allow("ip0"), "table was reset, so the budget starts over");
        Assert.Equal(1, limiter.TrackedClients);
    }

    [Fact]
    public void DefaultCapIsTenThousandClients()
    {
        var limiter = new RateLimiter(1);

        for (var i = 0; i < 10_001; i++) limiter.Allow("ip" + i);
        Assert.Equal(10_001, limiter.TrackedClients);

        // One entry past the cap, the table is dropped on the next request.
        limiter.Allow("ip0");
        Assert.Equal(1, limiter.TrackedClients);
    }
}
