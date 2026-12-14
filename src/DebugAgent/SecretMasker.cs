using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DebugAgents;

/// <summary>
/// Unified secret redaction used at both the engine egress boundary and individual inspectors.
/// Always uses <see cref="MaskedValue"/> ("[REDACTED]") and provides no mechanism to disable redaction.
/// </summary>
internal static class SecretMasker
{
    public const string MaskedValue = "[REDACTED]";

    private const int MaxJsonDepth = 16;

    // M3 rule 2: single-word secret roots (matched on normalized tokens).
    private static readonly HashSet<string> SingleWordSecretRoots = new(StringComparer.Ordinal)
    {
        "password", "passwords",
        "passwd",
        "pwd",
        "passphrase",
        "secret", "secrets",
        "token", "tokens",
        "credential", "credentials",
        "authorization",
        "cookie", "cookies",
        "jwt",
        "bearer",
        "dsn",
    };

    // Compacted forms of multi-word roots when written without separators or casing (e.g. "apikey").
    private static readonly HashSet<string> CompactedSecretRoots = new(StringComparer.Ordinal)
    {
        "apikey", "apikeys", "xapikey",
        "accesskey", "accesskeys",
        "privatekey", "privatekeys",
        "signingkey", "signingkeys",
        "encryptionkey", "encryptionkeys",
        "setcookie", "setcookies",
        "sessionid", "sessionids",
        "connectionstring", "connectionstrings",
        "clientsecret", "clientsecrets",
        "accountkey", "accountkeys",
        "sharedaccesskey", "sharedaccesskeys",
    };

    // Adjacent two-word secret roots (after separator + camelCase tokenization).
    private static readonly HashSet<(string First, string Second)> TwoWordSecretRoots = new()
    {
        ("api", "key"), ("api", "keys"),
        ("access", "key"), ("access", "keys"),
        ("private", "key"), ("private", "keys"),
        ("signing", "key"), ("signing", "keys"),
        ("encryption", "key"), ("encryption", "keys"),
        ("set", "cookie"), ("set", "cookies"),
        ("session", "id"), ("session", "ids"),
        ("connection", "string"), ("connection", "strings"),
        ("client", "secret"), ("client", "secrets"),
        ("account", "key"), ("account", "keys"),
    };

    // M3 rule 3: metadata tokens that describe a secret rather than holding a secret value.
    private static readonly HashSet<string> MetadataWords = new(StringComparer.Ordinal)
    {
        "count", "size", "length", "enabled", "present", "type", "name",
        "ttl", "expiry", "max", "min", "limit", "timeout", "age",
        "status", "policy", "algorithm", "configured", "required", "rotation",
    };

    // M3 rule 4: value-pattern regexes applied to all strings regardless of key name.
    // PEM private key blocks are masked by RedactPem (one linear pass), not by a regex.

    // The leading whitespace is horizontal only ([^\S\r\n]): under Multiline, `^` matches at every
    // line start and `\s*` would also eat the newlines, so a run of blank lines was rescanned from
    // each of its line starts and the scan grew with the square of the run's length (M8 rule R).
    // A line's indentation is matched the same way as before; the redacted text does not change.
    private static readonly Regex SensitiveHeaderLineRegex = new(
        @"^([^\S\r\n]*(?:Authorization|Cookie|Set-Cookie|X-API-Key)\s*:\s*)(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex UriPasswordRegex = new(
        @"(\b[a-z][a-z0-9+.-]{1,15}://[^/@:\s]*:)([^/@\s]+)(@)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QueryParamRegex = new(
        @"([?&])([^=&#\s]+)=([^&#\s]*)",
        RegexOptions.Compiled);

    private static readonly Regex ConnStringSecretRegex = new(
        @"(^|[;,]\s*)(Password|Pwd|AccountKey|SharedAccessKey|Secret|AccessKey|ApiKey|Token)\s*=\s*([^;,\r\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AuthSchemeRegex = new(
        @"\b(Bearer|Basic)\s+(?!\[REDACTED\])([A-Za-z0-9._~+/=-]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Rule R7 (docs/design/m8-rules.md, revised 2026-12-14): eyJ, at least 4 base64url characters,
    // then two or more dot-separated segments, later ones possibly empty (an encrypted token whose
    // key is not in it has an empty second segment). Every further segment belongs to the token, so
    // a five-segment token is masked whole, never its first three segments. \b stands in for the
    // lookarounds that forbid a letter, digit or underscore right next to the token.
    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{4,}(?:\.[A-Za-z0-9_-]*){2,}\b",
        RegexOptions.Compiled);

    private static readonly Regex SecretPrefixRegex = new(
        @"\b(?:sk-(?:proj-|live-|test-|ant-api\d+-|or-v\d+-)?[A-Za-z0-9_-]{8,}|ghp_[A-Za-z0-9_]{10,}|github_pat_[A-Za-z0-9_]{10,}|AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[0-9A-Za-z-]{10,}|glpat-[0-9A-Za-z_-]{10,}|hvs\.[0-9A-Za-z_-]{10,})\b",
        RegexOptions.Compiled);

    // M3 rule 6 lets a session-listing tool show an 8-character SHA-256 prefix instead of the raw ID. The
    // hash is written as sha256:xxxxxxxx so the egress redactor can tell it from a raw ID (the same form
    // in Go, Ruby, Python and Node) and keep it under a session-id key.
    private static readonly Regex HashedSessionIdRegex = new(
        @"\Asha256:[0-9a-f]{8}\z",
        RegexOptions.Compiled);

    /// <summary>
    /// Determines whether <paramref name="key"/> names a secret value according to M3 rules 2 &amp; 3:
    /// case-insensitive, ignores '-', '_', whitespace, splits camelCase/PascalCase, matches secret roots,
    /// and exempts metadata keys (count, policy, has_*, is_*, etc.).
    /// </summary>
    public static bool IsSecretKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        var segments = key.Split(new[] { ':', '.', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        var allTokens = new List<string>();
        List<string>? lastSegmentTokens = null;

        foreach (var seg in segments)
        {
            var segTokens = TokenizeSegment(seg);
            if (segTokens.Count > 0)
            {
                allTokens.AddRange(segTokens);
                lastSegmentTokens = segTokens;
            }
        }

        if (allTokens.Count == 0) return false;

        // Metadata prefix exemption: keys (or leaf segments) starting with "has" or "is".
        if (allTokens[0] is "has" or "is") return false;
        if (lastSegmentTokens != null && lastSegmentTokens[0] is "has" or "is") return false;

        // Metadata word exemption.
        foreach (var token in allTokens)
        {
            if (MetadataWords.Contains(token))
                return false;
        }

        // Single-word and compacted secret roots.
        foreach (var token in allTokens)
        {
            if (SingleWordSecretRoots.Contains(token) || CompactedSecretRoots.Contains(token))
                return true;
        }

        // Adjacent two-word secret roots.
        for (var i = 0; i < allTokens.Count - 1; i++)
        {
            if (TwoWordSecretRoots.Contains((allTokens[i], allTokens[i + 1])))
                return true;
        }

        // Adjacent three-word secret root: shared access key(s).
        for (var i = 0; i < allTokens.Count - 2; i++)
        {
            if (allTokens[i] == "shared" && allTokens[i + 1] == "access" && allTokens[i + 2] is "key" or "keys")
                return true;
        }

        return false;
    }

    /// <summary>A session-ID key (its tokens, joined, contain "sessionid"), the keys rule 6 talks about.</summary>
    internal static bool IsSessionIdKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var joined = string.Concat(key.Split(new[] { ':', '.', '/' }, StringSplitOptions.RemoveEmptyEntries).SelectMany(TokenizeSegment));
        return joined.Contains("sessionid", StringComparison.Ordinal);
    }

    private static bool IsHashedSessionId(string? value) =>
        value is not null && HashedSessionIdRegex.IsMatch(value);

    private static List<string> TokenizeSegment(string segment)
    {
        var tokens = new List<string>();
        var start = -1;

        for (var i = 0; i <= segment.Length; i++)
        {
            var isAlnum = i < segment.Length && char.IsLetterOrDigit(segment[i]);
            if (isAlnum)
            {
                if (start < 0) start = i;
                else
                {
                    var prev = segment[i - 1];
                    var curr = segment[i];
                    var nextIsLower = i + 1 < segment.Length && char.IsLower(segment[i + 1]);

                    // Split camelCase ("apiKey" -> "api", "Key") and acronym boundaries ("APIKey" -> "API", "Key").
                    if (((char.IsLower(prev) || char.IsDigit(prev)) && char.IsUpper(curr))
                        || (char.IsUpper(prev) && char.IsUpper(curr) && nextIsLower))
                    {
                        tokens.Add(segment[start..i].ToLowerInvariant());
                        start = i;
                    }
                }
            }
            else if (start >= 0)
            {
                tokens.Add(segment[start..i].ToLowerInvariant());
                start = -1;
            }
        }

        return tokens;
    }

    /// <summary>
    /// Masks PEM private key blocks in one left-to-right pass. Same meaning as the two regex passes it
    /// replaces (<c>-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----</c>,
    /// then <c>-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*</c>): from each BEGIN header the block ends at
    /// the first END header after it; a BEGIN with no END after it masks everything to the end of the text.
    /// The lazy block pattern was quadratic on a flood of BEGIN headers: every header restarted the search
    /// for an END and each search ran to the end of the text (M8 rule R). Returns <paramref name="text"/>
    /// itself when it holds no private key header.
    /// </summary>
    internal static string RedactPem(string text)
    {
        if (!text.Contains(PemBeginPrefix, StringComparison.Ordinal)) return text;

        StringBuilder? masked = null;
        var copied = 0;       // start of the part of text not yet copied to the result
        var searchFrom = 0;   // where the next BEGIN header is looked for
        while (true)
        {
            var begin = IndexOfPemHeader(text, PemBeginPrefix, searchFrom, out var beginLength);
            if (begin < 0) break;

            var end = IndexOfPemHeader(text, PemEndPrefix, begin + beginLength, out var endLength);
            var blockEnd = end >= 0 ? end + endLength : text.Length;

            masked ??= new StringBuilder(text.Length);
            masked.Append(text, copied, begin - copied);
            masked.Append(MaskedValue);
            copied = blockEnd;

            if (end < 0) break; // truncated block: everything to the end is masked, nothing follows
            searchFrom = blockEnd;
        }

        if (masked == null) return text;
        masked.Append(text, copied, text.Length - copied);
        return masked.ToString();
    }

    private const string PemBeginPrefix = "-----BEGIN ";
    private const string PemEndPrefix = "-----END ";
    private const string PemKeyWords = "PRIVATE KEY";
    private const string PemDashes = "-----";

    /// <summary>
    /// First header at or after <paramref name="from"/> that reads <c>prefix + [A-Z0-9 ]* + PRIVATE KEY-----</c>,
    /// exactly what the old patterns matched: a run of uppercase letters, digits and spaces that ends with
    /// <c>PRIVATE KEY</c> and is followed by five dashes. Advances one character past a candidate that does
    /// not validate, so every character is examined a bounded number of times.
    /// </summary>
    private static int IndexOfPemHeader(string text, string prefix, int from, out int length)
    {
        length = 0;
        for (var at = text.IndexOf(prefix, from, StringComparison.Ordinal);
             at >= 0;
             at = text.IndexOf(prefix, at + 1, StringComparison.Ordinal))
        {
            var runStart = at + prefix.Length;
            var runEnd = runStart;
            while (runEnd < text.Length && IsPemHeaderChar(text[runEnd])) runEnd++;

            if (runEnd - runStart < PemKeyWords.Length) continue;
            if (string.Compare(text, runEnd - PemKeyWords.Length, PemKeyWords, 0, PemKeyWords.Length, StringComparison.Ordinal) != 0) continue;
            if (runEnd + PemDashes.Length > text.Length || !text.AsSpan(runEnd, PemDashes.Length).SequenceEqual(PemDashes)) continue;

            length = runEnd + PemDashes.Length - at;
            return at;
        }
        return -1;
    }

    private static bool IsPemHeaderChar(char c) =>
        (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c == ' ';

    /// <summary>
    /// Redacts secret patterns embedded in arbitrary text (PEM blocks, headers, URI credentials,
    /// sensitive query parameters, connection string secrets, Bearer/Basic tokens, JWTs, secret prefixes).
    /// </summary>
    public static string RedactString(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        var result = RedactPem(text);
        result = SensitiveHeaderLineRegex.Replace(result, $"$1{MaskedValue}");
        if (result.Contains("://", StringComparison.Ordinal))
            result = UriPasswordRegex.Replace(result, $"$1{MaskedValue}$3");
        result = QueryParamRegex.Replace(result, static m =>
        {
            var paramName = m.Groups[2].Value;
            if (IsSecretKey(paramName)
                || paramName.Equals("sig", StringComparison.OrdinalIgnoreCase)
                || paramName.Equals("signature", StringComparison.OrdinalIgnoreCase))
            {
                return $"{m.Groups[1].Value}{paramName}={MaskedValue}";
            }
            return m.Value;
        });
        result = ConnStringSecretRegex.Replace(result, $"$1$2={MaskedValue}");
        result = AuthSchemeRegex.Replace(result, $"$1 {MaskedValue}");
        result = JwtRegex.Replace(result, MaskedValue);
        result = SecretPrefixRegex.Replace(result, MaskedValue);
        return result;
    }

    /// <summary>
    /// Recursively redacts a serialized JSON payload (objects, arrays, nested JSON strings, and plain strings).
    /// Returns the original <paramref name="json"/> string reference unchanged when no redaction occurs.
    /// Falls back to <see cref="RedactString"/> if <paramref name="json"/> cannot be parsed.
    /// </summary>
    public static string RedactJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return json ?? "";
        try
        {
            var root = JsonNode.Parse(json);
            if (root == null) return json;
            var redacted = RedactNode(root, parentKey: null, depth: 0, out var changed);
            // Tool-result serialization keeps non-ASCII unescaped (M6 rule 9).
            return changed ? (redacted?.ToJsonString(ToolResultFormatter.JsonOptions) ?? "null") : json;
        }
        catch (JsonException)
        {
            return RedactString(json);
        }
    }

    /// <summary>
    /// If <paramref name="value"/> is a JSON object or array string, parses and recursively redacts it;
    /// otherwise applies value-pattern redaction via <see cref="RedactString"/>.
    /// Returns the original <paramref name="value"/> reference unchanged when nothing is redacted.
    /// </summary>
    public static string RedactStringOrJson(string? value) => RedactStringOrJson(value, 0, out _);

    private static string RedactStringOrJson(string? value, int depth, out bool changed)
    {
        changed = false;
        if (string.IsNullOrEmpty(value)) return value ?? "";

        if (depth < MaxJsonDepth)
        {
            var span = value.AsSpan().Trim();
            if (span.Length >= 2 && ((span[0] == '{' && span[^1] == '}') || (span[0] == '[' && span[^1] == ']')))
            {
                try
                {
                    var parsed = JsonNode.Parse(value);
                    if (parsed is JsonObject or JsonArray)
                    {
                        var redacted = RedactNode(parsed, parentKey: null, depth: depth + 1, out var innerChanged);
                        if (!innerChanged) return value;
                        changed = true;
                        return redacted?.ToJsonString(ToolResultFormatter.JsonOptions) ?? MaskedValue;
                    }
                }
                catch (JsonException)
                {
                    // Not valid JSON (e.g., truncated body) — fall back to string value-pattern redaction.
                }
            }
        }

        var scrubbed = RedactString(value);
        if (string.Equals(scrubbed, value, StringComparison.Ordinal))
            return value;
        changed = true;
        return scrubbed;
    }

    private static JsonNode? RedactNode(JsonNode? node, string? parentKey, int depth, out bool changed)
    {
        changed = false;
        if (node == null) return null;

        var kind = node.GetValueKind();
        if (parentKey != null && IsSecretKey(parentKey))
        {
            // M3 rule 2: redact strings, numbers, objects, and arrays; keep booleans and null.
            if (kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Object or JsonValueKind.Array)
            {
                if (kind == JsonValueKind.String && node is JsonValue existing && existing.TryGetValue<string>(out var existingStr)
                    && (string.Equals(existingStr, MaskedValue, StringComparison.Ordinal)
                        || (IsSessionIdKey(parentKey) && IsHashedSessionId(existingStr))))
                {
                    return node;
                }
                changed = true;
                return JsonValue.Create(MaskedValue);
            }
            return node;
        }

        if (depth >= MaxJsonDepth)
            return node;

        if (node is JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (var k in keys)
            {
                var original = obj[k];
                var updated = RedactNode(original, k, depth + 1, out var childChanged);
                if (childChanged)
                {
                    changed = true;
                    if (!ReferenceEquals(updated, original))
                        obj[k] = updated;
                }
            }
            return obj;
        }

        if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                var original = arr[i];
                var updated = RedactNode(original, null, depth + 1, out var childChanged);
                if (childChanged)
                {
                    changed = true;
                    if (!ReferenceEquals(updated, original))
                        arr[i] = updated;
                }
            }
            return arr;
        }

        if (kind == JsonValueKind.String && node is JsonValue val && val.TryGetValue<string>(out var str))
        {
            var redacted = RedactStringOrJson(str, depth + 1, out var strChanged);
            if (!strChanged) return node;
            changed = true;
            return JsonValue.Create(redacted);
        }

        return node;
    }

    public static string MaskIfSecret(string? key, string value) =>
        IsSecretKey(key) ? MaskedValue : RedactStringOrJson(value);

    public static string? MaskIfSecretOrNull(string? key, string? value) =>
        value == null ? null : MaskIfSecret(key, value);

    public static string MaskConnectionString(string? connStr) =>
        string.IsNullOrEmpty(connStr) ? "" : RedactString(connStr);
}
