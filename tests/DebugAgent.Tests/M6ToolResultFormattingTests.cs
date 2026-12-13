using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DebugAgent.Tests;

// Regression tests for M6 (budgeted, shape-aware formatting of tool results):
// within budget untouched; array / string / depth trimming with rounds 20 -> 10 -> 5 -> 2;
// top-level wrappers; key collisions; fallback; UTF-16 surrogate safety; non-ASCII unescaped;
// budget wiring (DEBUG_AGENT_TOOL_RESULT_MAX_CHARS / configuration section); engine paths
// (mutating, single read-only, concurrent read-only batch) and the ASP.NET Core middleware.
[Collection("MutatingFlag")]
public class M6ToolResultFormattingTests
{
    private const int MinBudget = ToolResultFormatter.MinBudget;
    private const string DepthMark = "[object, depth limit]";

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string FormatJson(string json, int budget) =>
        ToolResultFormatter.ApplyBudget(json, budget);

    private static string FormatValue(object? value, int budget) =>
        ToolResultFormatter.Format(value, budget);

    private static string Rows(int count, int pad, Func<int, object?>? extra = null)
    {
        var rows = Enumerable.Range(0, count).Select(i =>
        {
            var dict = new Dictionary<string, object?> { ["n"] = i, ["p"] = new string('x', pad) };
            if (extra != null) dict["b"] = extra(i);
            return dict;
        });
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["rows"] = rows },
            ToolResultFormatter.JsonOptions);
    }

    // ── Rule 3: within budget untouched ────────────────────────────────────────

    [Fact]
    public void WithinBudget_ReturnsTheExactOriginalStringAndAddsNoKeys()
    {
        // A 2 KB list of 60 short items stays complete (and is NOT cut to 20).
        var items = Enumerable.Range(0, 60).Select(i => new { id = $"item-{i:D3}", value = i * 3 }).ToArray();
        var original = ToolResultFormatter.SerializeUnformatted(new { items, total = 60 });

        var output = FormatJson(original, ToolResultFormatter.DefaultBudget);

        Assert.True(output.Length < 3000, $"test payload should be about 2 KB, got {output.Length}");
        Assert.Same(original, output); // not re-serialized, not trimmed
        Assert.DoesNotContain("truncated", output, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(60, doc.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void WithinBudget_TypedRecordAndDictionaryResultsStayByteIdentical()
    {
        object typed = new Point(1, 2);
        var dict = new Dictionary<string, object?> { ["a"] = 1, ["b"] = "中文", ["c"] = new[] { 1, 2, 3 } };

        foreach (var value in new object[] { typed, dict })
        {
            var original = ToolResultFormatter.SerializeUnformatted(value);
            Assert.Same(original, ToolResultFormatter.ApplyBudget(original, ToolResultFormatter.DefaultBudget));
            Assert.Equal(original, FormatValue(value, ToolResultFormatter.DefaultBudget));
        }
    }

    [Fact]
    public void WithinBudget_JustUnderDefaultIsNotTrimmedAndJustOverIs()
    {
        var justUnder = "{\"pad\":\"" + new string('p', 11000) + "\"}"; // 11011 chars
        var justOver = "{\"pad\":\"" + new string('p', 12100) + "\"}"; // 12111 chars

        Assert.Same(justUnder, FormatJson(justUnder, ToolResultFormatter.DefaultBudget));

        var over = FormatJson(justOver, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(over);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    // ── Rule 4a: arrays ────────────────────────────────────────────────────────

    [Fact]
    public void ArrayOf100_AtTheMinimumBudgetKeeps10_AddsSiblingCountAndTopLevelFlag()
    {
        // ~62 chars per row: keep 20 is ~1.3 KB (too big for 1000), keep 10 fits.
        var output = FormatJson(Rows(100, 50), MinBudget);
        using var doc = JsonDocument.Parse(output);

        Assert.True(output.Length <= MinBudget, $"output {output.Length} > budget {MinBudget}");
        Assert.Equal(10, doc.RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(90, doc.RootElement.GetProperty("rows_truncated").GetInt32());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void ArrayOf100_WithDefaultBudgetKeeps20()
    {
        var output = FormatJson(Rows(100, 200), ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        Assert.True(output.Length <= ToolResultFormatter.DefaultBudget);
        Assert.Equal(20, doc.RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(80, doc.RootElement.GetProperty("rows_truncated").GetInt32());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void ArraysWith50ItemsOrFewerAreNeverCutWhileOtherThingsAreTrimmed()
    {
        var big = JsonSerializer.Serialize(
            Enumerable.Range(0, 100).Select(i => new { n = i, p = new string('x', 100) }).ToArray(),
            ToolResultFormatter.JsonOptions);
        var json = "{\"small\":" + JsonSerializer.Serialize(Enumerable.Range(0, 50).ToArray(), ToolResultFormatter.JsonOptions)
                   + ",\"big\":" + big + ",\"pad\":\"" + new string('z', 5000) + "\"}";

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(50, doc.RootElement.GetProperty("small").GetArrayLength());
        Assert.False(doc.RootElement.TryGetProperty("small_truncated", out _));
        Assert.Equal(20, doc.RootElement.GetProperty("big").GetArrayLength());
        Assert.Equal(80, doc.RootElement.GetProperty("big_truncated").GetInt32());
        Assert.EndsWith("… [truncated, total 5000 chars]", doc.RootElement.GetProperty("pad").GetString(), StringComparison.Ordinal);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void NestedArrays_AreTrimmedRecursivelyWithSiblingsAtEachLevel()
    {
        var json = "{\"groups\":[{\"name\":\"g\",\"rows\":" +
                   JsonSerializer.Serialize(Enumerable.Range(0, 80).ToArray(), ToolResultFormatter.JsonOptions) +
                   "},{\"name\":\"h\",\"rows\":" +
                   JsonSerializer.Serialize(Enumerable.Range(0, 70).ToArray(), ToolResultFormatter.JsonOptions) +
                   "}],\"pad\":\"" + new string('q', 15000) + "\"}";

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);
        var groups = doc.RootElement.GetProperty("groups");
        Assert.Equal(2, groups.GetArrayLength()); // outer has 2 items -> not cut
        Assert.Equal(20, groups[0].GetProperty("rows").GetArrayLength());
        Assert.Equal(60, groups[0].GetProperty("rows_truncated").GetInt32());
        Assert.Equal(20, groups[1].GetProperty("rows").GetArrayLength());
        Assert.Equal(50, groups[1].GetProperty("rows_truncated").GetInt32());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void ArrayInsideArray_IsWrappedAsItemsWithItemsTruncated()
    {
        var inner = JsonSerializer.Serialize(
            Enumerable.Range(0, 70).Select(i => new { n = i, p = new string('y', 100) }).ToArray(),
            ToolResultFormatter.JsonOptions);
        var json = "{\"outer\":[" + inner + "," + inner + "],\"meta\":\"m\"}";

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);
        var outer = doc.RootElement.GetProperty("outer");
        Assert.Equal(2, outer.GetArrayLength());
        foreach (var innerArray in outer.EnumerateArray())
        {
            Assert.Equal(20, innerArray.GetProperty("items").GetArrayLength());
            Assert.Equal(50, innerArray.GetProperty("items_truncated").GetInt32());
            Assert.False(innerArray.TryGetProperty("truncated", out _)); // flag only at the top level
        }
        Assert.Equal("m", doc.RootElement.GetProperty("meta").GetString());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    // ── Rule 4b: strings ───────────────────────────────────────────────────────

    [Fact]
    public void StringOver2000_KeepsFirst2000PlusSuffix()
    {
        // Three 5000-character strings: about 15 KB, over the default budget.
        var output = FormatJson("{\"t1\":\"" + new string('a', 5000) + "\",\"t2\":\"" + new string('b', 5000) +
                                "\",\"t3\":\"" + new string('c', 5000) + "\"}", ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        var t1 = doc.RootElement.GetProperty("t1").GetString()!;
        Assert.Equal(2000 + "… [truncated, total 5000 chars]".Length, t1.Length);
        Assert.EndsWith("… [truncated, total 5000 chars]", t1, StringComparison.Ordinal);
        Assert.Equal(new string('a', 2000), t1[..2000]);
        Assert.EndsWith("… [truncated, total 5000 chars]", doc.RootElement.GetProperty("t2").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("… [truncated, total 5000 chars]", doc.RootElement.GetProperty("t3").GetString(), StringComparison.Ordinal);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void CjkAroundTheCutPoint_IsCutByCharacterNotByByte()
    {
        // 2100 CJK characters next to enough padding to exceed the budget: keep the first 2000 characters, then the suffix.
        var cjk = string.Concat(Enumerable.Repeat("汉字", 1050)); // 2100 chars
        var output = FormatJson("{\"日志\":\"" + cjk + "\",\"pad\":\"" + new string('p', 11000) + "\"}", ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        var value = doc.RootElement.GetProperty("日志").GetString()!;
        Assert.Equal(string.Concat(Enumerable.Repeat("汉字", 1000)), value[..2000]);
        Assert.EndsWith("… [truncated, total 2100 chars]", value, StringComparison.Ordinal);
        Assert.DoesNotContain("\uFFFD", value);
    }

    [Fact]
    public void EmojiSurrogatePair_IsNeverSplitAtTheCutPoint()
    {
        var emoji = "😀"; // U+1F600: two UTF-16 code units
        var value = new string('x', 1999) + emoji + new string('y', 3000); // UTF-16 length 5001
        var output = FormatJson(JsonSerializer.Serialize(new Dictionary<string, object?> { ["a"] = value, ["b"] = new string('z', 9000) },
                ToolResultFormatter.JsonOptions), ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        var a = doc.RootElement.GetProperty("a").GetString()!;
        Assert.Equal(new string('x', 1999) + "… [truncated, total 5001 chars]", a);
        Assert.DoesNotContain("\uFFFD", output);
        Assert.EndsWith("… [truncated, total 9000 chars]", doc.RootElement.GetProperty("b").GetString(), StringComparison.Ordinal);
    }

    // ── Rule 4c: depth ─────────────────────────────────────────────────────────

    [Fact]
    public void Depth_SevenIsReplacedAndDepthSixIsKept()
    {
        // top-level object = level 1; l1 = 2 ... l5 = 6 (kept), l6 = 7 (replaced).
        var json = "{\"l1\":{\"l2\":{\"l3\":{\"l4\":{\"l5\":{\"l6\":{\"l7\":{\"deep\":true},\"keep\":\"yes\"}}}}}},\"pad\":\"" +
                   new string('p', 15000) + "\"}";
        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        var l5 = doc.RootElement.GetProperty("l1").GetProperty("l2").GetProperty("l3").GetProperty("l4").GetProperty("l5");
        Assert.Equal(JsonValueKind.Object, l5.ValueKind); // level 6 kept
        Assert.Equal(DepthMark, l5.GetProperty("l6").GetString()); // level 7 replaced
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    // ── Rule 4: rounds ─────────────────────────────────────────────────────────

    [Fact]
    public void Rounds_TryKeep20Then10Then5Then2_EachFromTheOriginal()
    {
        // keep 20 -> keep 10 fits.
        var k10 = FormatJson(Rows(100, 1000), ToolResultFormatter.DefaultBudget);
        using (var doc = JsonDocument.Parse(k10))
        {
            Assert.Equal(10, doc.RootElement.GetProperty("rows").GetArrayLength());
            Assert.Equal(90, doc.RootElement.GetProperty("rows_truncated").GetInt32());
            Assert.Equal(1000, doc.RootElement.GetProperty("rows")[0].GetProperty("p").GetString()!.Length); // strings intact: round started from the original
        }

        // keep 10 -> keep 5 fits.
        var k5 = FormatJson(Rows(100, 2000), ToolResultFormatter.DefaultBudget);
        using (var doc = JsonDocument.Parse(k5))
        {
            Assert.Equal(5, doc.RootElement.GetProperty("rows").GetArrayLength());
            Assert.Equal(95, doc.RootElement.GetProperty("rows_truncated").GetInt32());
        }

        // keep 5 -> keep 2 fits.
        var k2 = FormatJson(Rows(100, 2000, _ => new string('y', 700)), ToolResultFormatter.DefaultBudget);
        using (var doc = JsonDocument.Parse(k2))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("rows").GetArrayLength());
            Assert.Equal(98, doc.RootElement.GetProperty("rows_truncated").GetInt32());
        }
    }

    // ── Rule 5: top-level shapes ───────────────────────────────────────────────

    [Fact]
    public void TopLevelArray_WithOmittedItems_IsWrappedWithItemsCountAndFlag()
    {
        var json = JsonSerializer.Serialize(
            Enumerable.Range(0, 100).Select(i => new { n = i, p = new string('y', 200) }).ToArray(),
            ToolResultFormatter.JsonOptions);

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.Equal(20, doc.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(80, doc.RootElement.GetProperty("items_truncated").GetInt32());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void TopLevelArray_WithoutOmittedItemsButTrimmedInside_HasItemsAndFlagOnly()
    {
        var json = JsonSerializer.Serialize(
            Enumerable.Range(0, 5).Select(_ => new string('s', 3000)).ToArray(), ToolResultFormatter.JsonOptions);

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(5, items.GetArrayLength());
        Assert.EndsWith("… [truncated, total 3000 chars]", items[0].GetString(), StringComparison.Ordinal);
        Assert.False(doc.RootElement.TryGetProperty("items_truncated", out _));
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void TopLevelString_IsWrappedAsResultWithFlag()
    {
        var output = FormatJson(JsonSerializer.Serialize(new string('x', 50000), ToolResultFormatter.JsonOptions),
            ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);

        Assert.Equal(new string('x', 2000) + "… [truncated, total 50000 chars]", doc.RootElement.GetProperty("result").GetString());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void TopLevelString_WhenTheWrapperDoesNotFit_FallsBackInsteadOfReturningTheBareTrimmedString()
    {
        var original = JsonSerializer.Serialize(new string('x', 50000), ToolResultFormatter.JsonOptions);

        var output = FormatJson(original, MinBudget); // the wrapper is about 2060 chars: too big for 1000

        Assert.True(output.Length <= MinBudget, $"fallback {output.Length} > budget {MinBudget}");
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.Equal("result too large", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal(original.Length, doc.RootElement.GetProperty("chars").GetInt64());
        Assert.Equal(601, doc.RootElement.GetProperty("preview").GetString()!.Length);
        Assert.False(output.StartsWith("\"", StringComparison.Ordinal)); // never the bare trimmed string
    }

    [Fact]
    public void TopLevelNumberBooleanOrNull_IsLeftAlone()
    {
        foreach (var json in new[] { "123456", "true", "null" })
            Assert.Same(json, FormatJson(json, MinBudget));
    }

    // ── Rule 6: key collisions ─────────────────────────────────────────────────

    [Fact]
    public void KeyCollision_FormatterValueWinsAfterTrimming_OriginalStaysWhenUntouched()
    {
        var rows = JsonSerializer.Serialize(Enumerable.Range(0, 100).Select(i => new { n = i, p = new string('x', 200) }).ToArray(),
            ToolResultFormatter.JsonOptions);
        var json = "{\"truncated\":false,\"rows\":" + rows + ",\"rows_truncated\":\"stale\"}";

        // Within budget: the tool's own keys stay exactly as they were.
        var untouched = FormatJson(json, ToolResultFormatter.MaxBudget);
        Assert.Same(json, untouched);

        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);
        using var doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(80, doc.RootElement.GetProperty("rows_truncated").GetInt32());
    }

    // ── Rule 7: fallback ───────────────────────────────────────────────────────

    [Fact]
    public void Fallback_IsValidJsonWithinBudget_WithCharsAndPreview()
    {
        var wide = new Dictionary<string, object?>();
        for (var i = 0; i < 4000; i++) wide[$"k{i:D4}"] = "vvvvvvvvvv";
        var original = ToolResultFormatter.SerializeUnformatted(wide);
        Assert.True(original.Length > ToolResultFormatter.DefaultBudget);

        foreach (var budget in new[] { ToolResultFormatter.DefaultBudget, MinBudget })
        {
            var output = FormatJson(original, budget);
            Assert.True(output.Length <= budget, $"fallback {output.Length} > budget {budget}");
            using var doc = JsonDocument.Parse(output); // valid JSON, never half a document
            var root = doc.RootElement;
            Assert.Equal("result too large", root.GetProperty("error").GetString());
            Assert.Equal(original.Length, root.GetProperty("chars").GetInt64());
            var preview = root.GetProperty("preview").GetString()!;
            Assert.Equal(budget >= 2400 ? 2001 : budget - 400 + 1, preview.Length);
            Assert.EndsWith("…", preview);
            Assert.Equal(original[..(preview.Length - 1)], preview[..^1]);
            Assert.Equal(3, root.EnumerateObject().Count());
        }
    }

    // ── Rule 9: non-ASCII unescaped ────────────────────────────────────────────

    [Fact]
    public void NonAscii_IsSerializedWithoutEscapes_AndStaysWithinBudgetWhereEscapesWouldNot()
    {
        // 2300 CJK characters: unescaped about 2.3 KB (within budget, untouched); escaped 2300 * 6 = 13.8 KB (over budget).
        var cjk = string.Concat(Enumerable.Repeat("汉", 2300));
        var output = FormatValue(new Dictionary<string, object?> { ["日志"] = cjk }, ToolResultFormatter.DefaultBudget);

        Assert.DoesNotContain("\\u", output, StringComparison.Ordinal);
        Assert.Contains("日志", output, StringComparison.Ordinal);
        Assert.Contains("汉", output, StringComparison.Ordinal);
        Assert.DoesNotContain("truncated", output, StringComparison.Ordinal); // untouched: within budget
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(cjk, doc.RootElement.GetProperty("日志").GetString());
    }

    [Fact]
    public void QuotesBackslashesAndControlCharactersAreEscaped_HtmlSensitiveOnesStayRawLikeTheReference()
    {
        var text = "a\"b\\c<>&'+`\u00e9汉\n";
        var output = FormatValue(new Dictionary<string, object?> { ["k"] = text }, ToolResultFormatter.DefaultBudget);

        Assert.Contains("\\\"", output, StringComparison.Ordinal); // quote stays two characters, not \u0022
        Assert.Contains("\\\\", output, StringComparison.Ordinal);
        Assert.Contains("\\n", output, StringComparison.Ordinal);
        Assert.Contains("<>&'+`", output, StringComparison.Ordinal); // not HTML-escaped, like the reference's compact JSON
        Assert.Contains("é汉", output, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(text, doc.RootElement.GetProperty("k").GetString());
    }

    // ── Rule 11: do not damage the data ────────────────────────────────────────

    [Fact]
    public void Numbers_KeepTheirExactDigitsThroughTrimming()
    {
        var json = "{\"a\":1.0,\"b\":1e5,\"c\":123456789012345678901234567890,\"d\":-0.50,\"e\":1E+2,\"pad\":\"" +
                   new string('p', 5000) + "\"}";
        var output = FormatJson(json, ToolResultFormatter.DefaultBudget);

        Assert.Contains("\"a\":1.0", output, StringComparison.Ordinal);
        Assert.Contains("\"b\":1e5", output, StringComparison.Ordinal);
        Assert.Contains("\"c\":123456789012345678901234567890", output, StringComparison.Ordinal);
        Assert.Contains("\"d\":-0.50", output, StringComparison.Ordinal);
        Assert.Contains("\"e\":1E+2", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolResultObject_IsNeverMutated()
    {
        var list = Enumerable.Range(0, 100).Select(i => new string('x', 200)).ToList();
        var dict = new Dictionary<string, object?> { ["rows"] = list, ["pad"] = new string('p', 5000) };

        var output = FormatValue(dict, ToolResultFormatter.DefaultBudget);

        Assert.True(output.Length <= ToolResultFormatter.DefaultBudget);
        Assert.Equal(100, list.Count);
        Assert.Equal(2, dict.Count);
        Assert.Equal(5000, ((string)dict["pad"]!).Length);
    }

    [Fact]
    public void RedactionRunsBeforeTheBudgetCheck()
    {
        // A 15000-character value under a secret key collapses to [REDACTED] long before the budget is applied.
        var output = FormatValue(new Dictionary<string, object?> { ["api_key"] = new string('k', 15000) }, MinBudget);
        Assert.Equal("{\"api_key\":\"[REDACTED]\"}", output);
        Assert.DoesNotContain("truncated", output, StringComparison.Ordinal);
    }

    // ── Rule 1: budget setting ─────────────────────────────────────────────────

    [Theory]
    [InlineData("100", 1000)]
    [InlineData("0", 1000)]
    [InlineData("-5", 1000)]
    [InlineData("999999", 100000)]
    [InlineData("1500", 1500)]
    [InlineData("1000", 1000)]
    [InlineData("100000", 100000)]
    [InlineData("abc", 12000)]
    [InlineData("1500.7", 12000)]
    [InlineData("", 12000)]
    [InlineData("   ", 12000)]
    [InlineData(null, 12000)]
    // An integer is exactly an optional sign plus ASCII digits (plan rule 1, 2026-12-13).
    [InlineData("+500", 1000)]
    [InlineData("0500", 1000)]
    [InlineData(" 500 ", 12000)] // whitespace is not trimmed away
    [InlineData("1_000", 12000)]
    [InlineData("1e3", 12000)]
    [InlineData("500x", 12000)]
    [InlineData("１２３", 12000)] // non-ASCII digits
    [InlineData("99999999999999999999", 100000)] // out of Int32 range: still an integer, clamped
    public void Budget_ReadsTheEnvironmentVariableWithClamping(string? raw, int expected)
    {
        using var plain = new EnvironmentScope("DEBUG_AGENT_TOOL_RESULT_MAX_CHARS", raw);
        using var nested = new EnvironmentScope("DEBUG_AGENT__TOOL_RESULT_MAX_CHARS", null);
        Assert.Equal(expected, AgentConfig.FromEnvironment().ToolResultMaxChars);
    }

    [Fact]
    public void Budget_AcceptsTheNestedSpellingAndTheConfigurationSection()
    {
        using (new EnvironmentScope("DEBUG_AGENT_TOOL_RESULT_MAX_CHARS", null))
        using (var nested = new EnvironmentScope("DEBUG_AGENT__TOOL_RESULT_MAX_CHARS", "2500"))
            Assert.Equal(2500, AgentConfig.FromEnvironment().ToolResultMaxChars);

        using (new EnvironmentScope("DEBUG_AGENT_TOOL_RESULT_MAX_CHARS", null))
        using (new EnvironmentScope("DEBUG_AGENT__TOOL_RESULT_MAX_CHARS", null))
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DebugAgent:ToolResultMaxChars"] = "0",
            }).Build();
            var services = new ServiceCollection();
            services.AddDebugAgent(configuration);
            Assert.Equal(1000, services.BuildServiceProvider().GetRequiredService<AgentConfig>().ToolResultMaxChars);

            // The environment overrides the configuration section.
            using var env = new EnvironmentScope("DEBUG_AGENT_TOOL_RESULT_MAX_CHARS", "7777");
            services = new ServiceCollection();
            services.AddDebugAgent(configuration);
            Assert.Equal(7777, services.BuildServiceProvider().GetRequiredService<AgentConfig>().ToolResultMaxChars);
        }
    }

    // ── Rule 10: every engine path ─────────────────────────────────────────────

    [Fact]
    public async Task Engine_SingleReadOnlyPath_HugeResultIsWithinBudgetValidJsonAndMarkedTruncated()
    {
        var reg = new ToolRegistry();
        reg.Register(HugeReadOnly("huge_single", 0));
        var captured = new ConcurrentQueue<string>();
        await using var llm = await StartMockLlmAsync(captured, ("c0", "huge_single"));
        var engine = BuildEngine(reg, llm);

        await engine.ChatAsync("go", "m6-single", new ChatCallback());

        var content = SingleToolMessage(captured, "c0");
        AssertBudgetedRowsResult(content, 100, 98);
    }

    [Fact]
    public async Task Engine_MutatingPath_HugeResultIsWithinBudgetValidJsonAndMarkedTruncated()
    {
        var reg = new ToolRegistry();
        reg.Register(new ToolDefinition
        {
            Name = "huge_mutating",
            Description = "mutating tool with a huge result",
            Mutating = true,
            IsAsync = true,
            AsyncFunc = (_, _) => Task.FromResult<object>(HugeRows(0)),
        });
        var captured = new ConcurrentQueue<string>();
        await using var llm = await StartMockLlmAsync(captured, ("c0", "huge_mutating"));
        var engine = BuildEngine(reg, llm, c => c.AllowMutatingTools = true);
        try
        {
            await engine.ChatAsync("go", "m6-mutating", new ChatCallback());
        }
        finally
        {
            GlobalRegistry.SetAllowMutatingTools(false);
        }

        var content = SingleToolMessage(captured, "c0");
        AssertBudgetedRowsResult(content, 100, 98);
    }

    [Fact]
    public async Task Engine_ConcurrentReadOnlyBatch_EveryResultIsWithinBudgetValidJsonAndInCallOrder()
    {
        var reg = new ToolRegistry();
        var plan = Enumerable.Range(0, 6).Select(i => ($"c{i}", $"huge_batch_{i}")).ToArray();
        foreach (var (_, name) in plan) reg.Register(HugeReadOnly(name, name[^1] - '0'));
        var captured = new ConcurrentQueue<string>();
        await using var llm = await StartMockLlmAsync(captured, plan);
        var engine = BuildEngine(reg, llm);

        await engine.ChatAsync("go", "m6-batch", new ChatCallback());

        var messages = ToolMessages(captured);
        Assert.Equal(6, messages.Count);
        for (var i = 0; i < 6; i++)
        {
            var (id, content) = messages[i];
            Assert.Equal($"c{i}", id);
            var (n, truncated) = AssertBudgetedRowsResult(content, 100, 98);
            Assert.Equal(i * 1000, n); // each tool returned its own payload: results stay paired with their call
            Assert.Equal(98, truncated);
        }
    }

    [Fact]
    public async Task Engine_BudgetComesFromTheEnvironmentThroughTheConfiguration()
    {
        using var env = new EnvironmentScope("DEBUG_AGENT_TOOL_RESULT_MAX_CHARS", "1500");
        using var nested = new EnvironmentScope("DEBUG_AGENT__TOOL_RESULT_MAX_CHARS", null);
        var reg = new ToolRegistry();
        reg.Register(HugeReadOnly("huge_env", 0));
        var captured = new ConcurrentQueue<string>();
        await using var llm = await StartMockLlmAsync(captured, ("c0", "huge_env"));
        var cfg = AgentConfig.FromEnvironment();
        cfg.LLM.BaseUrl = llm.Urls.First();
        cfg.LLM.Model = "test-model";
        cfg.LLM.MaxToolRounds = 5;
        var engine = new DebugEngine(cfg, reg);
        await engine.ChatAsync("go", "m6-env", new ChatCallback());

        var content = SingleToolMessage(captured, "c0");
        Assert.True(content.Length <= 1500, $"tool message {content.Length} > 1500");
        Assert.True(content.Length > MinBudget); // 1500 is honoured, not the minimum
    }

    [Fact]
    public async Task Middleware_TestServer_ToolResultInSseStreamIsWithinBudgetAndValidJson()
    {
        var reg = new ToolRegistry();
        reg.Register(HugeReadOnly("huge_http", 0));
        await using var llm = await StartMockLlmAsync(new ConcurrentQueue<string>(), ("c0", "huge_http"));
        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.MaxBodyBytes = 4096;
            c.ToolResultMaxChars = MinBudget;
            c.LLM.BaseUrl = llm.Urls.First();
            c.LLM.Model = "test-model";
            c.LLM.MaxToolRounds = 5;
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddDebugAgent(cfg);
        builder.Services.AddSingleton(new DebugEngine(cfg, reg));
        await using var app = builder.Build();
        app.MapDebugAgent();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsync("/agent/api/chat",
            new StringContent("{\"message\":\"go\",\"sessionId\":\"m6-http\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var sse = await response.Content.ReadAsStringAsync();

        var line = Assert.Single(sse.Split('\n'), l => l.StartsWith("data: huge_http: ", StringComparison.Ordinal));
        var content = line["data: huge_http: ".Length..];
        AssertBudgetedRowsResult(content, 100, 98);
        Assert.Contains("event: done", sse);
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private sealed record Point(int X, int Y);

    private static Dictionary<string, object?> HugeRows(int variant) => new()
    {
        ["rows"] = Enumerable.Range(0, 100)
            .Select(i => new Dictionary<string, object?> { ["n"] = variant * 1000 + i, ["p"] = new string('x', 200) })
            .ToList(),
        ["total"] = 100,
    };

    private static ToolDefinition HugeReadOnly(string name, int variant) => new()
    {
        Name = name,
        Description = "read-only tool with a huge result",
        IsAsync = true,
        AsyncFunc = (_, _) => Task.FromResult<object>(HugeRows(variant)),
    };

    private static DebugEngine BuildEngine(ToolRegistry reg, WebApplication llm, Action<AgentConfig>? mutate = null)
    {
        var cfg = TestHostFactory.HardeningConfig(c =>
        {
            c.ToolResultMaxChars = MinBudget;
            c.LLM.MaxToolRounds = 5;
            mutate?.Invoke(c);
        });
        cfg.LLM.BaseUrl = llm.Urls.First();
        cfg.LLM.Model = "test-model";
        cfg.LLM.ApiKey = "test-key";
        return new DebugEngine(cfg, reg);
    }

    // Starts a mock LLM whose FIRST answer requests the given tool calls (bodies are captured);
    // later answers finish the turn.
    private static async Task<WebApplication> StartMockLlmAsync(ConcurrentQueue<string> captured,
        params (string Id, string Name)[] toolCalls)
    {
        var round = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            captured.Enqueue(await reader.ReadToEndAsync());
            var r = Interlocked.Increment(ref round);
            ctx.Response.ContentType = "text/event-stream";
            string chunk;
            if (r == 1)
            {
                var calls = toolCalls.Select((c, i) => new
                {
                    index = i,
                    id = c.Id,
                    type = "function",
                    function = new { name = c.Name, arguments = "{}" },
                }).ToArray();
                chunk = JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta = new { tool_calls = calls }, finish_reason = "tool_calls" } },
                });
            }
            else
            {
                chunk = JsonSerializer.Serialize(new
                {
                    choices = new[] { new { delta = new { content = "Done." }, finish_reason = "stop" } },
                });
            }
            await ctx.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n");
        });
        await app.StartAsync();
        return app;
    }

    private static List<(string Id, string Content)> ToolMessages(ConcurrentQueue<string> captured)
    {
        var second = captured.ToArray()[1];
        using var doc = JsonDocument.Parse(second);
        return doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .Select(m => (m.GetProperty("tool_call_id").GetString()!, m.GetProperty("content").GetString()!))
            .ToList();
    }

    private static string SingleToolMessage(ConcurrentQueue<string> captured, string id)
    {
        var messages = ToolMessages(captured);
        var (callId, content) = Assert.Single(messages);
        Assert.Equal(id, callId);
        return content;
    }

    // The budgeted form of HugeRows at budget 1000: keep 2 rows, rows_truncated = 98, truncated = true.
    private static (int FirstN, int Truncated) AssertBudgetedRowsResult(string content, int originalRows, int expectedOmitted)
    {
        Assert.True(content.Length <= MinBudget, $"tool message is {content.Length} chars, budget {MinBudget}");
        using var doc = JsonDocument.Parse(content); // valid JSON
        var root = doc.RootElement;
        Assert.Equal(originalRows, root.GetProperty("total").GetInt32());
        Assert.Equal(originalRows - expectedOmitted, root.GetProperty("rows").GetArrayLength());
        Assert.Equal(expectedOmitted, root.GetProperty("rows_truncated").GetInt32());
        Assert.True(root.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("\\n... (truncated", content, StringComparison.Ordinal); // the old hard cut is gone
        return (root.GetProperty("rows")[0].GetProperty("n").GetInt32(), expectedOmitted);
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }
}
