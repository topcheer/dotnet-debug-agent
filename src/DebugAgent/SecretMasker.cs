using System.Text.RegularExpressions;

namespace DebugAgents;

/// <summary>
/// Shared secret-key detection and redaction helpers used across configuration,
/// environment, security, database, and Redis inspectors so masking stays consistent.
/// </summary>
internal static class SecretMasker
{
    public const string MaskedValue = "***masked***";

    private static readonly string[] SecretKeyPatterns =
    {
        "KEY",
        "SECRET",
        "PASSWORD",
        "PASSWD",
        "PASSPHRASE",
        "PWD",
        "TOKEN",
        "CREDENTIAL",
        "CONN",
        "API",
        "PRIVATE",
        "AUTH",
    };

    private static readonly Regex ConnStringSecretRegex = new(
        @"(^|[;,]\s*)(Password|Pwd|Secret|AccountKey|SharedAccessKey|AccessKey|ApiKey|Token)\s*=\s*([^;,]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UriPasswordRegex = new(
        @"([a-z][a-z0-9+.-]*://[^/@:\s]*:)([^/@\s]*)(@)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsSecretKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        var upper = key.ToUpperInvariant();
        foreach (var pattern in SecretKeyPatterns)
        {
            if (upper.Contains(pattern, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static string MaskIfSecret(string? key, string value) =>
        IsSecretKey(key) ? MaskedValue : value;

    public static string? MaskIfSecretOrNull(string? key, string? value) =>
        value == null ? null : (IsSecretKey(key) ? MaskedValue : value);

    public static string MaskConnectionString(string? connStr)
    {
        if (string.IsNullOrEmpty(connStr)) return "";
        var masked = ConnStringSecretRegex.Replace(connStr, "$1$2=***");
        masked = UriPasswordRegex.Replace(masked, "$1***$3");
        return masked;
    }
}
