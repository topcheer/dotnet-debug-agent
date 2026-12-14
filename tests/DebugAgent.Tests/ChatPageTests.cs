using System.Text;
using System.Text.RegularExpressions;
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

    // Export helper for page-tests/run.sh: writes ChatPage.Html only when CHAT_PAGE_OUT is set.
    [Fact]
    public void ExportChatPageHtmlForPageTests()
    {
        Assert.False(string.IsNullOrWhiteSpace(ChatPage.Html));
        var outputPath = Environment.GetEnvironmentVariable("CHAT_PAGE_OUT");
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outputPath, ChatPage.Html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    [Fact]
    public void B1_BasePathComputedInBrowserWithoutServerPlaceholder()
    {
        var matches = Regex.Matches(ChatPage.Html, @"BASE_PATH\s*=\s*window\.location\.pathname\.replace\(\s*/\\/\+\$/\s*,\s*''\s*\)");
        Assert.Single(matches);
        Assert.DoesNotMatch(@"BASE_PATH\s*=\s*['""`]", ChatPage.Html);
        Assert.DoesNotContain("__BASE_PATH__", ChatPage.Html);
    }

    [Fact]
    public void C1_1_ClientUsesAbortControllerAndFetchSignal()
    {
        Assert.Contains("new AbortController()", ChatPage.Html);
        Assert.Matches(@"\bsignal:\s", ChatPage.Html);
    }

    [Fact]
    public void C1_2_U1_U2_StopButtonStatesAriaLabelAndEscapeKey()
    {
        Assert.True(Regex.Matches(ChatPage.Html, @"setSendState\(").Count >= 2);
        Assert.Matches(@"data-state|dataset\.state", ChatPage.Html);
        Assert.True(Regex.Matches(ChatPage.Html, @"stopGeneration\(\)").Count >= 2);
        Assert.Matches(@"aria-label=""Stop generating""|'aria-label',\s*'Stop generating'|ariaLabel\s*=\s*'Stop generating'", ChatPage.Html);
        Assert.Matches(@"['""]Send['""]", ChatPage.Html);
        Assert.Matches(@"['""]Stop['""]", ChatPage.Html);
        Assert.Matches(@"Stopping(?:\u2026|\\u2026)", ChatPage.Html);
        Assert.DoesNotContain("Stopping...", ChatPage.Html);
        Assert.Matches(@"['""]Escape['""]", ChatPage.Html);
    }

    [Fact]
    public void C1_3_StoppedNoticeIsAppended()
    {
        Assert.Matches(@"addSystemNotice\(\s*'Stopped'\s*\)", ChatPage.Html);
    }

    [Fact]
    public void C3_1_ViewportSupportsCoverAndInteractiveWidget()
    {
        Assert.Contains("viewport-fit=cover", ChatPage.Html);
        Assert.Contains("interactive-widget=resizes-content", ChatPage.Html);
    }

    [Fact]
    public void C3_2_MobileBreakpointLayoutSafeAreasAndTouchTargets()
    {
        Assert.Matches(@"@media\s*\(max-width:\s*640px\)", ChatPage.Html);
        Assert.Contains("100dvh", ChatPage.Html);
        Assert.Contains("safe-area-inset-top", ChatPage.Html);
        Assert.Contains("safe-area-inset-bottom", ChatPage.Html);
        Assert.Matches(@"font-size:\s*16px", ChatPage.Html);
        Assert.True(Regex.Matches(ChatPage.Html, @"44px").Count >= 2);
        Assert.Contains(".message-avatar", ChatPage.Html);
    }

    [Fact]
    public void C3_3_VisualViewportResizeScrollsToBottom()
    {
        Assert.Contains("visualViewport", ChatPage.Html);
    }

    [Fact]
    public void C3_4_CodeBlocksDoNotWrapAndScrollWithMomentum()
    {
        Assert.Matches(@"white-space:\s*pre\b", ChatPage.Html);
        Assert.Matches(@"overflow-x:\s*auto", ChatPage.Html);
        Assert.Matches(@"-webkit-overflow-scrolling:\s*touch", ChatPage.Html);
    }

    [Fact]
    public void C2_1_HighlightFunctionIsBuiltIn()
    {
        Assert.Contains("function highlight(", ChatPage.Html);
    }

    [Fact]
    public void C2_2_C2_6_HighlightDefinesAllSevenTokenClassesInScriptAndCss()
    {
        string[] tokenClasses = ["tok-k", "tok-s", "tok-n", "tok-c", "tok-t", "tok-l", "tok-f"];
        foreach (var cls in tokenClasses)
        {
            var pattern = $@"class=""{cls}""|'{cls}'|""{cls}""|{cls}\s*\{{";
            Assert.True(Regex.Matches(ChatPage.Html, pattern).Count >= 2, $"Expected {cls} in both CSS and script");
        }
        Assert.Equal(7, Regex.Matches(ChatPage.Html, @"\.tok-[a-z]\s*\{").Count);
    }

    [Fact]
    public void C2_3_HighlightSkipsLargeBlocksOver20000CharsAndRunsOnFinalize()
    {
        Assert.Contains("20000", ChatPage.Html);
        Assert.Contains("renderMarkdown(currentAgentContent._rawText, true)", ChatPage.Html);
    }

    [Fact]
    public void C3_5_ToolBadgesSingleLineEllipsisAndTwoRowCollapse()
    {
        Assert.Contains(".tool-badge .tool-name", ChatPage.Html);
        Assert.Contains("text-overflow: ellipsis", ChatPage.Html);
        Assert.Contains("tool-badge-hidden", ChatPage.Html);
        Assert.Contains("tool-badge-more", ChatPage.Html);
        Assert.Contains("function updateToolBadgesCollapse(", ChatPage.Html);
    }
}
