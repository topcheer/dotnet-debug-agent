using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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

    // The second shape the leader's adversarial set found (docs/design/probes/m8/perf/shapes.json,
    // `pem_flood`): PEM BEGIN headers without an END. PemBlockRegex, the lazy block pattern,
    // restarted its search for an END at every header and each search ran to the end of the text
    // (8.36 ms at 50,000 characters, 34.46 ms at 100,000: 4.1x per doubling). The whole text is
    // masked from the first BEGIN to the end, as before.
    private static string PemFlood(int chars)
    {
        const string unit = "-----BEGIN PRIVATE KEY-----\n";
        var sb = new StringBuilder(chars + unit.Length);
        while (sb.Length < chars) sb.Append(unit);
        return sb.ToString(0, chars);
    }

    [Fact]
    public void M8R_RedactString_AFloodOfPemBeginHeadersStaysLinear()
    {
        // About 256,000 characters (9,150 lines of 28) and its double.
        const int size = 256_000;
        var small = PemFlood(size);
        var large = PemFlood(size * 2);

        Assert.Equal("[REDACTED]", SecretMasker.RedactString(small));
        Assert.Equal("[REDACTED]", SecretMasker.RedactString(large));

        var smallMs = Fastest(() => SecretMasker.RedactString(small));
        var largeMs = Fastest(() => SecretMasker.RedactString(large));

        Assert.True(smallMs < 200, $"{size} characters took {smallMs:F1} ms (bar: 200 ms; quadratic before the fix)");
        Assert.True(largeMs <= 3 * smallMs + 1.0,
            $"doubling the input took {largeMs:F2} ms against {smallMs:F2} ms (bar: at most 3x)");
    }

    // R4 control: the two regex passes that RedactPem replaced, verbatim, as the reference.
    private static readonly Regex ReferencePemBlock = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Compiled);
    private static readonly Regex ReferencePemTruncated = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*",
        RegexOptions.Compiled);

    private static string ReferenceRedactPem(string text) =>
        ReferencePemTruncated.Replace(
            ReferencePemBlock.Replace(text, SecretMasker.MaskedValue),
            SecretMasker.MaskedValue);

    [Fact]
    public void M8R_RedactPem_ProducesExactlyWhatTheTwoPassRegexesProduced()
    {
        // Directed cases around every edge of the two patterns.
        // A newline inside a serialized JSON string is the two characters backslash and n; built from
        // character codes so that neither list below needs an escape sequence for it.
        var backslash = new string(new[] { '\\' });
        var backslashN = backslash + "n";
        var quote = new string(new[] { '"' });
        var directed = new List<string>
        {
            "",
            "no key here",
            "-----BEGIN PRIVATE KEY-----",
            "-----BEGIN PRIVATE KEY-----\nMIIE...-----END PRIVATE KEY-----",
            "a-----BEGIN RSA PRIVATE KEY-----\nx\n-----END RSA PRIVATE KEY-----b",
            "-----BEGIN PRIVATE KEY-----\n-----BEGIN PRIVATE KEY-----\n-----END PRIVATE KEY-----\ntrailing",
            "-----BEGIN PRIVATE KEY-----\nno end\n-----BEGIN PRIVATE KEY-----\n-----END PRIVATE KEY-----\nafter",
            "-----BEGIN PRIVATE KEY-----\n-----end private key-----\n",
            "-----BEGIN PRIVATE KEY-----\n-----END CERTIFICATE-----\n",
            "-----BEGIN PRIVATE KEY-----\n-----ENDPRIVATE KEY-----\n",
            "-----BEGIN  PRIVATE KEY-----\n-----END  RSA  PRIVATE KEY-----\n",
            "-----BEGIN ENCRYPTED PRIVATE KEY-----\n-----END ENCRYPTED PRIVATE KEY-----\n",
            "-----BEGIN OPENSSH PRIVATE KEY-----\n-----END OPENSSH PRIVATE KEY-----\n",
            "-----begin private key-----\n-----end private key-----\n",
            "-----BEGINPRIVATE KEY-----\n",
            "-----BEGIN PRIVATE KEY----\n",
            "-----BEGIN PRIVATE KEY----X\n",
            "-----BEGIN PRIVATE KEYX-----\n",
            "-----BEGIN PRIVATE KEY-----X\n-----END PRIVATE KEY-----",
            "-----BEGIN 123 PRIVATE KEY-----\n-----END 456 PRIVATE KEY-----\n",
            "-----END PRIVATE KEY-----\n-----BEGIN PRIVATE KEY-----\n",
            "[REDACTED]-----BEGIN PRIVATE KEY-----[REDACTED]",
            "-----BEGIN PRIVATE KEY-----------END PRIVATE KEY-----",
            "-----BEGIN PRIVATE KEY----------END PRIVATE KEY-----",
            // A serialized JSON string value: its newlines are the two characters backslash and n.
            "{\"k\":\"-----BEGIN PRIVATE KEY-----" + backslashN + "MIIB" + backslashN + "-----END PRIVATE KEY-----" + backslashN + "\"}",
            "-----BEGIN RSA PRIVATE KEY-----" + backslashN + "no end" + backslashN,
        };
        foreach (var text in directed)
            Assert.Equal(ReferenceRedactPem(text), SecretMasker.RedactPem(text));

        // Fixed-seed random corpus over the same vocabulary.
        var tokens = new[]
        {
            "-----BEGIN ", "-----END ", "-----", "PRIVATE KEY", "PRIVATE KEY-----", "RSA ", "EC ", "0123 ", "  ",
            "CERTIFICATE", "-----BEGIN PRIVATE KEY-----", "-----END PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----",
            "-----END EC PRIVATE KEY-----", "\n", "abc", "x", "[REDACTED]", "-", "--", "-----BEGIN PRIVATE KEY---",
            "-----BEGIN PRIVATE KEY-----\n", "-----END PRIVATE KEY-----\n", "private key", "-----End PRIVATE KEY-----",
            backslashN, quote, backslash + quote + ":", "k" + quote + ":", // the JSON-escaped newline and the framing of a JSON string value
        };
        var random = new Random(20261214);
        for (var c = 0; c < 5000; c++)
        {
            var count = random.Next(0, 40);
            var sb = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                sb.Append(tokens[random.Next(tokens.Length)]);
                if (random.Next(4) == 0) sb.Append((char)random.Next(32, 127));
            }
            var text = sb.ToString();
            Assert.Equal(ReferenceRedactPem(text), SecretMasker.RedactPem(text));
        }
    }
}
