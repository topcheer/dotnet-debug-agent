using System.Diagnostics;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// M8 rule R: the redactor must stay fast on long strings. Measured with the leader's script
// (redaction entry the engine calls before formatting, alone; warm process): the four inputs
// of rule R2 were inside the bar before any change. One other shape was quadratic:
// SensitiveHeaderLineRegex began with `^(\s*...)` under Multiline, and `\s` matches newlines,
// so a run of blank lines was rescanned from every line start (about 4x per doubling; 30,000
// newline characters took about 208 ms). The leading `\s*` now matches horizontal whitespace only.
public class M8RedactorSpeedTests
{
    private const int BarMs = 200;

    [Fact]
    public void M8R_RedactString_OnARunOfBlankLinesStaysFast()
    {
        var text = new string('\n', 30000);
        Assert.Equal(text, SecretMasker.RedactString(text)); // warm

        var sw = Stopwatch.StartNew();
        var output = SecretMasker.RedactString(text);
        sw.Stop();

        Assert.Equal(text, output);
        Assert.True(sw.ElapsedMilliseconds < 100, $"30,000 whitespace characters took {sw.ElapsedMilliseconds} ms (quadratic before the fix: about 208 ms)");
    }

    [Fact]
    public void M8R_RedactJson_OnTheFourLongStringInputsStaysWithinTheBar()
    {
        var l1 = JsonSerializer.Serialize(new Dictionary<string, object?> { ["pad"] = new string('x', 15000) }, ToolResultFormatter.JsonOptions);
        var l2 = JsonSerializer.Serialize(new Dictionary<string, object?> { ["pad"] = new string('x', 50000) }, ToolResultFormatter.JsonOptions);
        var l3 = JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["pad"] = "eyJhbGciOiJIUzI1NiJ9." + string.Concat(Enumerable.Repeat("AbCdEfGh12", 1500)) + "." + string.Concat(Enumerable.Repeat("Zx9Yy8Xx7Ww6", 12)),
            },
            ToolResultFormatter.JsonOptions);
        var a = JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["rows"] = Enumerable.Range(0, 2000)
                    .Select(i => (object?)new Dictionary<string, object?> { ["id"] = i, ["p"] = new string('x', 100) })
                    .ToList(),
            },
            ToolResultFormatter.JsonOptions);

        // Warm process, then the fastest of a few runs per case (the bar leaves room for noise).
        foreach (var json in new[] { l1, l2, l3, a }) SecretMasker.RedactJson(json);

        var l1Ms = Fastest(() => SecretMasker.RedactJson(l1));
        var l2Ms = Fastest(() => SecretMasker.RedactJson(l2));
        var l3Ms = Fastest(() => SecretMasker.RedactJson(l3));
        var aMs = Fastest(() => SecretMasker.RedactJson(a));

        Assert.Equal(l1, SecretMasker.RedactJson(l1));
        Assert.Equal(l2, SecretMasker.RedactJson(l2));
        Assert.Equal("{\"pad\":\"[REDACTED]\"}", SecretMasker.RedactJson(l3));
        Assert.Equal(a, SecretMasker.RedactJson(a));

        Assert.True(l1Ms <= BarMs && l2Ms <= BarMs && l3Ms <= BarMs && aMs <= BarMs,
            $"L1 {l1Ms:F1} ms, L2 {l2Ms:F1} ms, L3 {l3Ms:F1} ms, A {aMs:F1} ms (bar {BarMs} ms each)");
        Assert.True(l2Ms <= 5 * l1Ms + 1.0, $"L2 took {l2Ms:F2} ms against L1 {l1Ms:F2} ms (bar: at most 5x)");
    }

    // R4: the mask format and what is redacted stay as they were. A sensitive header line is
    // still redacted when blank lines or indentation precede it, and only that line changes.
    [Fact]
    public void M8R_RedactString_SensitiveHeaderLineAfterBlankLinesAndIndentationIsStillRedacted()
    {
        const string text = "\n\n   Authorization: Bearer abc123\n\tCookie: sid=1\nX-API-Key: k-123456\nSet-Cookie: a=b\nKeep: me\n";
        var output = SecretMasker.RedactString(text);
        Assert.Equal("\n\n   Authorization: [REDACTED]\n\tCookie: [REDACTED]\nX-API-Key: [REDACTED]\nSet-Cookie: [REDACTED]\nKeep: me\n", output);
    }

    private static double Fastest(Func<string> call)
    {
        var best = double.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            call();
            best = Math.Min(best, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }
        return best;
    }
}
