using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DebugAgents;

/// <summary>
/// Budgeted, shape-aware formatting of tool results (M6). The engine serializes a tool result,
/// redacts it (<see cref="SecretMasker.RedactJson"/>), and hands the string to <see cref="ApplyBudget"/>:
/// within the budget the string is returned untouched; over budget, arrays are trimmed (keep 20, 10, 5, 2,
/// each round starting from the original), long strings are cut at 2000 characters with a suffix, deep
/// containers are replaced, and the top level is wrapped/marked so the output is always valid JSON.
/// </summary>
internal static class ToolResultFormatter
{
    public const int DefaultBudget = 12000;
    public const int MinBudget = 1000;
    public const int MaxBudget = 100000;

    private const int ArrayLimit = 50;
    private const int StringLimit = 2000;
    private const int DepthLimit = 6;
    private static readonly int[] Keeps = { 20, 10, 5, 2 };

    public const string DepthMark = "[object, depth limit]";
    private const string TruncatedKey = "truncated";
    private const string TruncatedSuffix = "_truncated";
    private const string ItemsKey = "items";
    private const string Ellipsis = "…";

    /// <summary>
    /// Encoder for tool results: non-ASCII characters stay unescaped (a CJK character costs one character of
    /// the budget, not six) and a quote inside a string value stays <c>\"</c> (two characters, not the six of
    /// <c>\u0022</c>), which is exactly how the other agents serialize. <see cref="JavaScriptEncoder.Create(UnicodeRanges.All)"/>
    /// was rejected because it writes every embedded quote as <c>\u0022</c>: results that carry JSON text
    /// (response bodies, cached values, the fallback preview) would cost up to six times their size.
    /// The strings only travel inside JSON bodies (the LLM request and the SSE data line, which the chat
    /// page never renders as HTML), so the HTML-sensitive characters may stay unescaped like in the reference.
    /// </summary>
    public static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    /// <summary>Serializer options used wherever a tool result string is produced.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new() { Encoder = Encoder };

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = Encoder };

    /// <summary>Clamps a budget to <see cref="MinBudget"/>..<see cref="MaxBudget"/>.</summary>
    public static int NormalizeBudget(int chars) => Math.Clamp(chars, MinBudget, MaxBudget);

    /// <summary>
    /// Parses the raw budget setting (<c>DEBUG_AGENT_TOOL_RESULT_MAX_CHARS</c> / <c>ToolResultMaxChars</c>).
    /// The value must be exactly an optional sign followed by ASCII digits to count as an integer
    /// (<c>+500</c> and <c>0500</c> are 500); surrounding whitespace, underscores (<c>1_000</c>), floats
    /// and non-ASCII digits are not integers and mean <paramref name="fallback"/>, like unset or empty.
    /// An integer is clamped, so values below 1000 (0 and negatives included) become 1000 and values
    /// above 100000 become 100000.
    /// </summary>
    public static int ParseBudget(string? raw, int fallback = DefaultBudget)
    {
        if (!TryParsePlainInteger(raw, out var parsed)) return NormalizeBudget(fallback);
        return NormalizeBudget(parsed);
    }

    private static bool TryParsePlainInteger(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text)) return false;

        var digits = text.AsSpan();
        if (digits[0] is '+' or '-') digits = digits[1..];
        if (digits.Length == 0) return false;
        foreach (var c in digits)
        {
            if (c < '0' || c > '9') return false;
        }

        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value)) return true;
        // Only ASCII digits, but outside Int32 range: the clamp result is known without the exact value.
        value = text[0] == '-' ? int.MinValue : int.MaxValue;
        return true;
    }

    /// <summary>
    /// The engine's tool-result path: serialize, redact, then apply the budget. Returns the exact
    /// serialized-and-redacted string when it fits.
    /// </summary>
    public static string Format(object? result, int budget) =>
        ApplyBudget(SerializeUnformatted(result), budget);

    /// <summary>Serializes a tool result the way the engine does and redacts it (no budget applied).</summary>
    internal static string SerializeUnformatted(object? result) =>
        SecretMasker.RedactJson(JsonSerializer.Serialize(result, JsonOptions));

    /// <summary>
    /// Applies the character budget to an already serialized and redacted tool result. Within budget the
    /// very same string instance is returned; otherwise the shape-aware rounds run, and when none fits,
    /// a valid fallback object is produced.
    /// </summary>
    internal static string ApplyBudget(string original, int budget)
    {
        budget = NormalizeBudget(budget);
        if (original.Length <= budget) return original;

        try
        {
            using var document = JsonDocument.Parse(original);
            foreach (var keep in Keeps)
            {
                var (text, changed) = TrimTop(document.RootElement, keep);
                if (!changed) break; // nothing trimmable: later rounds would change nothing either
                if (text.Length <= budget) return text;
            }
        }
        catch (JsonException)
        {
            // Not parseable (cannot normally happen: the string comes from the serializer) -> fallback below.
        }

        var previewLength = budget >= 2400 ? 2000 : budget - 400;
        return BuildFallback(original, previewLength, budget);
    }

    // ── rounds ────────────────────────────────────────────────────────────────

    private static (string Text, bool Changed) TrimTop(JsonElement root, int keep)
    {
        var changed = false;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            switch (root.ValueKind)
            {
                case JsonValueKind.Object:
                    WriteObject(root, 1, keep, writer, ref changed, topLevel: true);
                    break;
                case JsonValueKind.Array:
                    var count = root.GetArrayLength();
                    if (count > ArrayLimit)
                    {
                        writer.WriteStartObject();
                        writer.WritePropertyName(ItemsKey);
                        WriteArrayItems(writer, root, keep, 2, keep, ref changed);
                        writer.WriteNumber(ItemsKey + TruncatedSuffix, count - keep);
                        writer.WriteBoolean(TruncatedKey, true);
                        writer.WriteEndObject();
                        changed = true;
                    }
                    else
                    {
                        // Only emitted when something inside was trimmed; otherwise the round is discarded.
                        var probe = new ArrayBufferWriter<byte>();
                        var innerChanged = false;
                        using (var probeWriter = new Utf8JsonWriter(probe, WriterOptions))
                        {
                            WriteArrayItems(probeWriter, root, int.MaxValue, 2, keep, ref innerChanged);
                        }
                        if (!innerChanged) return (string.Empty, false);
                        writer.WriteStartObject();
                        writer.WritePropertyName(ItemsKey);
                        writer.WriteRawValue(probe.WrittenSpan, skipInputValidation: true);
                        writer.WriteBoolean(TruncatedKey, true);
                        writer.WriteEndObject();
                        changed = true;
                    }
                    break;
                case JsonValueKind.String:
                    var text = root.GetString()!;
                    if (text.Length <= StringLimit) return (string.Empty, false);
                    writer.WriteStartObject();
                    writer.WritePropertyName("result");
                    writer.WriteStringValue(CutString(text));
                    writer.WriteBoolean(TruncatedKey, true);
                    writer.WriteEndObject();
                    changed = true;
                    break;
                default:
                    // Top-level number, boolean or null: nothing to trim.
                    return (string.Empty, false);
            }

            writer.Flush();
        }

        return (Encoding.UTF8.GetString(buffer.WrittenSpan), changed);
    }

    private static void WriteObject(JsonElement obj, int level, int keep, Utf8JsonWriter writer, ref bool changed, bool topLevel)
    {
        // Keys the formatter itself owns in this round: the `<field>_truncated` sibling of every array it will
        // trim here, and the top-level `truncated` flag. The tool's own keys of the same names lose (rule 6/13).
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array
                && level + 1 <= DepthLimit
                && property.Value.GetArrayLength() > ArrayLimit)
            {
                owned.Add(property.Name + TruncatedSuffix);
            }
        }
        if (topLevel) owned.Add(TruncatedKey);

        writer.WriteStartObject();
        foreach (var property in obj.EnumerateObject())
        {
            if (owned.Contains(property.Name)) continue;

            var child = property.Value;
            if (child.ValueKind == JsonValueKind.Array)
            {
                var childLevel = level + 1;
                if (childLevel > DepthLimit)
                {
                    writer.WriteString(property.Name, DepthMark);
                    changed = true;
                    continue;
                }

                writer.WritePropertyName(property.Name);
                var count = child.GetArrayLength();
                if (count > ArrayLimit)
                {
                    WriteArrayItems(writer, child, keep, childLevel + 1, keep, ref changed);
                    writer.WriteNumber(property.Name + TruncatedSuffix, count - keep);
                    changed = true;
                }
                else
                {
                    WriteArrayItems(writer, child, int.MaxValue, childLevel + 1, keep, ref changed);
                }
            }
            else
            {
                writer.WritePropertyName(property.Name);
                WriteValue(child, level + 1, keep, writer, ref changed);
            }
        }

        if (topLevel && changed) writer.WriteBoolean(TruncatedKey, true);
        writer.WriteEndObject();
    }

    private static void WriteValue(JsonElement value, int level, int keep, Utf8JsonWriter writer, ref bool changed)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                if (level > DepthLimit)
                {
                    writer.WriteStringValue(DepthMark);
                    changed = true;
                    return;
                }
                WriteObject(value, level, keep, writer, ref changed, topLevel: false);
                return;

            case JsonValueKind.Array:
                if (level > DepthLimit)
                {
                    writer.WriteStringValue(DepthMark);
                    changed = true;
                    return;
                }
                var count = value.GetArrayLength();
                if (count > ArrayLimit)
                {
                    // An array nested directly in an array has no field name for a sibling: wrap it.
                    writer.WriteStartObject();
                    writer.WritePropertyName(ItemsKey);
                    WriteArrayItems(writer, value, keep, level + 1, keep, ref changed);
                    writer.WriteNumber(ItemsKey + TruncatedSuffix, count - keep);
                    writer.WriteEndObject();
                    changed = true;
                    return;
                }
                WriteArrayItems(writer, value, int.MaxValue, level + 1, keep, ref changed);
                return;

            case JsonValueKind.String:
                var text = value.GetString()!;
                if (text.Length > StringLimit)
                {
                    writer.WriteStringValue(CutString(text));
                    changed = true;
                    return;
                }
                value.WriteTo(writer); // raw copy: the encoder above decides the escaping
                return;

            default:
                value.WriteTo(writer); // numbers keep their exact digits; booleans and null pass through
                return;
        }
    }

    // Writes `[` + (the first `maxItems` items, or every item) + `]`; each item sits one level deeper
    // than the array, and nested arrays observe the round's `keep`.
    private static void WriteArrayItems(Utf8JsonWriter writer, JsonElement array, int maxItems, int itemLevel, int keep, ref bool changed)
    {
        writer.WriteStartArray();
        var written = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (written >= maxItems) break;
            WriteValue(item, itemLevel, keep, writer, ref changed);
            written++;
        }
        writer.WriteEndArray();
    }

    // ── fallback ──────────────────────────────────────────────────────────────

    private static string BuildFallback(string original, int previewLength, int budget)
    {
        while (true)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                writer.WriteStartObject();
                writer.WriteString("error", "result too large");
                writer.WriteNumber("chars", original.Length);
                writer.WriteString("preview", Cut(original, previewLength) + Ellipsis);
                writer.WriteEndObject();
                writer.Flush();
            }

            var text = Encoding.UTF8.GetString(buffer.WrittenSpan);
            // Escaping can make the preview longer than its raw length; shrink until the object fits the budget.
            if (text.Length <= budget || previewLength <= 0) return text;
            previewLength = Math.Max(0, previewLength / 2);
        }
    }

    // ── strings ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Keeps the first <see cref="StringLimit"/> characters of a value followed by the exact suffix
    /// <c>… [truncated, total N chars]</c>; never splits a UTF-16 surrogate pair at the cut.
    /// </summary>
    private static string CutString(string value) =>
        Cut(value, StringLimit) + Ellipsis + $" [truncated, total {value.Length} chars]";

    private static string Cut(string value, int max)
    {
        if (value.Length <= max) return value;
        if (max > 0 && char.IsHighSurrogate(value[max - 1]) && char.IsLowSurrogate(value[max])) max--;
        return value[..max];
    }
}
