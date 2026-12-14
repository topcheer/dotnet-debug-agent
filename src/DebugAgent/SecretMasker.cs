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
    private static readonly Regex PemBlockRegex = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----",
        RegexOptions.Compiled);

    private static readonly Regex PemTruncatedRegex = new(
        @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*",
        RegexOptions.Compiled);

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

    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\b",
        RegexOptions.Compiled);

    private static readonly Regex SecretPrefixRegex = new(
        @"\b(?:sk-(?:proj-|live-|test-|ant-api\d+-|or-v\d+-)?[A-Za-z0-9_-]{8,}|ghp_[A-Za-z0-9_]{10,}|github_pat_[A-Za-z0-9_]{10,}|AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[0-9A-Za-z-]{10,}|glpat-[0-9A-Za-z_-]{10,}|hvs\.[0-9A-Za-z_-]{10,})\b",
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
    /// Redacts secret patterns embedded in arbitrary text (PEM blocks, headers, URI credentials,
    /// sensitive query parameters, connection string secrets, Bearer/Basic tokens, JWTs, secret prefixes).
    /// </summary>
    public static string RedactString(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        var result = PemBlockRegex.Replace(text, MaskedValue);
        result = PemTruncatedRegex.Replace(result, MaskedValue);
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
                    && string.Equals(existingStr, MaskedValue, StringComparison.Ordinal))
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
