using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

public class ChatPageTests
{
    // Tool, metric and env-var names are full of underscores. The renderer used to
    // turn get_build_info into get<em>build</em>info and __init__ into bold "init".
    [Fact]
    public void IdentifiersWithUnderscoresAreNotRenderedAsEmphasis()
    {
        Assert.Contains("t = t.replace(/(?<![\\w>])(__[A-Za-z0-9]+__)(?![\\w<])/g, '<code>$1</code>');", ChatPage.Html);
        Assert.Contains("t = t.replace(/(?<![\\w>])__([^_]+)__(?!\\w)/g, '<strong>$1</strong>');", ChatPage.Html);
        Assert.Contains("t = t.replace(/(?<![\\w>])_([^_]+)_(?!\\w)/g, '<em>$1</em>');", ChatPage.Html);
        Assert.DoesNotContain("t = t.replace(/__([^_]+)__/g, '<strong>$1</strong>');", ChatPage.Html);
        Assert.DoesNotContain("(?<!_)_([^_]+)_(?!_)/g", ChatPage.Html);
    }
}
