using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DebugAgents;
using Xunit;

namespace DebugAgent.Tests;

// Rule R7 of docs/design/m8-rules.md (ruled and revised on 2026-12-14): what counts as a JWT-like
// token. A token starts with eyJ, goes on with at least 4 base64url characters and is followed by
// two or more dot-separated segments; every further segment belongs to the token and a segment
// after the first may be empty; nothing alphanumeric or an underscore sits right next to it; the
// whole token is masked. The 17 vectors are the leader's shared file, copied byte for byte into
// JwtVectors/jwt-vectors.json (docs/design/probes/m8/jwt-vectors.json, second version).
public class M8JwtRuleVectorsTests
{
    private const string SharedFileSha256Prefix = "9654a79139283c3a"; // second version, 17 vectors

    private static readonly string VectorsPath = Path.Combine(
        RepoRoot(), "tests", "DebugAgent.Tests", "JwtVectors", "jwt-vectors.json");

    private static readonly List<(string Name, bool Redacted, string Input, string[] Tokens)> Vectors = Load();

    public static IEnumerable<object[]> Cases()
    {
        foreach (var v in Vectors) yield return new object[] { v.Name, v.Redacted };
    }

    [Fact]
    public void R7_VectorFileIsTheSharedSecondVersionByteForByte()
    {
        var hash = SHA256.HashData(File.ReadAllBytes(VectorsPath));
        Assert.Equal(SharedFileSha256Prefix, Convert.ToHexString(hash).ToLowerInvariant()[..16]);
        Assert.Equal(17, Vectors.Count);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void R7_JwtLikeTokenIsMaskedAsAWholeOrLeftAlone(string name, bool redacted)
    {
        var vector = Vectors.Single(v => v.Name == name);
        var output = SecretMasker.RedactString(vector.Input);

        if (!redacted)
        {
            Assert.True(vector.Input == output, $"{name}: must come back unchanged, but it changed");
            return;
        }

        Assert.True(vector.Input != output, $"{name}: must be redacted, but the output is the input");
        foreach (var token in vector.Tokens)
        {
            foreach (var segment in token.Split('.').Where(s => s.Length >= 6))
            {
                Assert.False(output.Contains(segment, StringComparison.Ordinal),
                    $"{name}: a segment of {segment.Length} characters survived in the output ({segment[..Math.Min(12, segment.Length)]}...)");
            }
        }
    }

    private static List<(string, bool, string, string[])> Load()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(VectorsPath));
        var list = new List<(string, bool, string, string[])>();
        foreach (var v in doc.RootElement.GetProperty("vectors").EnumerateArray())
        {
            var tokens = v.TryGetProperty("tokens", out var t)
                ? t.EnumerateArray().Select(Text).ToArray()
                : Array.Empty<string>();
            list.Add((v.GetProperty("name").GetString()!, v.GetProperty("redacted").GetBoolean(), Join(v.GetProperty("parts")), tokens));
        }
        return list;
    }

    // A value is a string, or a list of parts in the form of `parts`.
    private static string Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : Join(value);

    // A part is a string, or {"repeat": [unit, times]}.
    private static string Join(JsonElement parts) =>
        string.Concat(parts.EnumerateArray().Select(part =>
            part.ValueKind == JsonValueKind.String
                ? part.GetString()!
                : string.Concat(Enumerable.Repeat(
                    part.GetProperty("repeat")[0].GetString()!,
                    part.GetProperty("repeat")[1].GetInt32()))));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "DebugAgent.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
